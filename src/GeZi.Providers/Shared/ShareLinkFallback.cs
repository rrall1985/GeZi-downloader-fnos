// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Collections.Generic;
using GeZi.Core.Api;
using GeZi.Core.Models;

namespace GeZi.Providers.Shared
{
    /// <summary>
    /// 分享批量取链失败后的**逐文件回退**共用零件（夸克 / UC 同构，共用一份）。
    ///
    /// <para>
    /// 背景：解析分享时拿到的是「解析那一刻 stoken 会话」下的 share_fid_token；
    /// 真正下载时批量取链会**新取一个 stoken**，再配上解析时的旧 token 一起发。
    /// token 与 stoken 会话不匹配时服务端会拒绝（业务 code 非 0，甚至非 JSON 的
    /// 412/403 网页）。上游桌面版的单文件路径 <c>ResolveShareLinkAsync</c> 靠
    /// 「失败 → 重解析换新 stoken + 新 token → 再试」绕开这一点；Web 批量路径
    /// 没有这层回退，于是整批一起失败。这里把「哪些文件没拿到链、相对目录怎么推、
    /// 成功结果怎么按原顺序组装」抽成纯函数，夸克与 UC 各自只负责逐文件重解析取链。
    /// </para>
    /// </summary>
    internal static class ShareLinkFallback
    {
        /// <summary>
        /// 文件在分享内的相对目录：由 <see cref="PanFileEntry.RelativePath"/>
        /// 去掉最后一段文件名得到（"电影/2026/a.mkv" → "电影/2026"）。
        /// RelativePath 为空 / 只有文件名时返回 ""（= 分享进入目录本身），
        /// 重解析时从进入目录直接按 fid 找文件。
        /// </summary>
        internal static string ShareRelDirOf(PanFileEntry file)
        {
            return ShareRelDirOf(file != null ? file.RelativePath : null);
        }

        internal static string ShareRelDirOf(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath))
                return "";
            string rel = relativePath.Trim().Trim('/', '\\');
            int cut = Math.Max(rel.LastIndexOf('/'), rel.LastIndexOf('\\'));
            if (cut <= 0)
                return "";
            return rel.Substring(0, cut).Trim('/', '\\');
        }

        /// <summary>
        /// 把批量取链的结果对齐回输入文件：返回「已拿到可用链的文件下标 → 链」
        /// 与「还没拿到链、需要逐文件回退的文件下标」。
        /// 对齐先按 fid（同 fid 多次出现时按顺序消费）；服务端没回 fid 的链
        /// 按顺序补给尚未覆盖的文件，避免误判成全部缺失而重复取链。
        /// </summary>
        internal static (Dictionary<int, DownloadLink> byIndex, List<int> missing) Plan(
            IList<PanFileEntry> files, IList<DownloadLink> batchLinks)
        {
            var byIndex = new Dictionary<int, DownloadLink>();
            var missing = new List<int>();
            if (files == null)
                return (byIndex, missing);

            var indexesByFid = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
            for (int i = 0; i < files.Count; i++)
            {
                string fid = files[i] != null ? files[i].Fid : null;
                if (string.IsNullOrEmpty(fid))
                    continue;
                Queue<int> q;
                if (!indexesByFid.TryGetValue(fid, out q))
                    indexesByFid[fid] = q = new Queue<int>();
                q.Enqueue(i);
            }

            var unassigned = new Queue<DownloadLink>();
            if (batchLinks != null)
            {
                foreach (var link in batchLinks)
                {
                    if (link == null || string.IsNullOrEmpty(link.DownloadUrl))
                        continue;
                    Queue<int> q;
                    if (!string.IsNullOrEmpty(link.Fid)
                        && indexesByFid.TryGetValue(link.Fid, out q) && q.Count > 0)
                    {
                        byIndex[q.Dequeue()] = link;
                    }
                    else
                    {
                        unassigned.Enqueue(link);
                    }
                }
            }

            for (int i = 0; i < files.Count; i++)
            {
                if (byIndex.ContainsKey(i))
                    continue;
                // 目录条目没有直链可取：调用方偶尔会把目录混在文件列表里传进来，
                // 不能把目录判成「缺链」去逐个重解析（既浪费请求又会组装出假链）。
                if (files[i] != null && files[i].IsDir)
                    continue;
                if (unassigned.Count > 0)
                    byIndex[i] = unassigned.Dequeue();
                else
                    missing.Add(i);
            }
            return (byIndex, missing);
        }

        /// <summary>
        /// 逐文件回退成功时组装一条 <see cref="DownloadLink"/>：
        /// Fid/Name/Size/哈希取自输入文件条目（服务端单文件取链只回直链 URL，
        /// 而上层按 Fid 把链对回相对路径与任务），URL 用回退取到的直链。
        /// </summary>
        internal static DownloadLink Assemble(PanFileEntry file, string url)
        {
            return new DownloadLink
            {
                Fid = file != null ? file.Fid : null,
                DownloadUrl = url,
                Name = file != null ? file.Name : null,
                Size = file != null ? file.Size : 0,
                Md5 = file != null ? file.Md5 : null,
                Sha1 = file != null ? file.Sha1 : null,
                Sha256 = file != null ? file.Sha256 : null,
            };
        }

        /// <summary>按输入文件顺序输出已成功的链（批量命中 + 逐文件回退命中）。</summary>
        internal static List<DownloadLink> InFileOrder(
            IList<PanFileEntry> files, Dictionary<int, DownloadLink> byIndex)
        {
            var result = new List<DownloadLink>();
            if (files == null || byIndex == null)
                return result;
            for (int i = 0; i < files.Count; i++)
            {
                DownloadLink link;
                if (byIndex.TryGetValue(i, out link) && link != null
                    && !string.IsNullOrEmpty(link.DownloadUrl))
                    result.Add(link);
            }
            return result;
        }
    }
}
