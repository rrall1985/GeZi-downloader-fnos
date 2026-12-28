// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 移植自上游 GeZi-downloader v2.5.0 的 C139 Provider，适配 fnOS/.NET 10。

using System;
using System.Text.RegularExpressions;

namespace GeZi.Providers.C139
{
    /// <summary>139 分享链接识别（纯函数）。</summary>
    public static class C139ShareLink
    {
        private static readonly Regex ShareWeb = new Regex(
            @"yun\.139\.com/shareweb/[^""'\s]*?/w/i/([A-Za-z0-9_-]+)", RegexOptions.Compiled);
        private static readonly Regex WI = new Regex(@"/w/i/([A-Za-z0-9_-]+)", RegexOptions.Compiled);
        private static readonly Regex MI = new Regex(@"/m/i\?([A-Za-z0-9_-]+)", RegexOptions.Compiled);
        private static readonly Regex LinkIdQuery = new Regex(
            @"[?&](?:linkID|linkId|linkid)=([A-Za-z0-9_-]+)", RegexOptions.Compiled);
        private static readonly Regex WPlain = new Regex(@"/w/([A-Za-z0-9_-]+)", RegexOptions.Compiled);
        private static readonly Regex Tail = new Regex(@"([A-Za-z0-9_-]{8,})(?:[?#]|$)", RegexOptions.Compiled);
        private static readonly Regex PwdQuery = new Regex(@"[?&]pwd=([A-Za-z0-9]+)", RegexOptions.Compiled);
        private static readonly Regex PwdCn = new Regex(
            @"(?:提取码|访问码|密码)[：:\s]*([A-Za-z0-9]{4,8})", RegexOptions.Compiled);

        /// <summary>是否 139 域名族（yun.139.com / caiyun.139.com）。</summary>
        public static bool LooksLike139(string text)
        {
            if (string.IsNullOrEmpty(text))
                return false;
            return text.IndexOf("yun.139.com", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("caiyun.139.com", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>从链接/文案提取 linkID 与提取码；认不出返回 false。</summary>
        public static bool TryParse(string text, out string linkId, out string passcode)
        {
            linkId = "";
            passcode = "";
            if (!LooksLike139(text))
                return false;

            // 去掉防爬注释与空白干扰（保留原文用于中文提取码）。
            string clean = Regex.Replace(text ?? "", @"/\*.*?\*/", "", RegexOptions.Singleline);
            string url = clean;
            int scheme = url.IndexOf("://", StringComparison.Ordinal);
            if (scheme < 0)
            {
                int host = url.IndexOf("139.com", StringComparison.OrdinalIgnoreCase);
                if (host < 0)
                    return false;
                int start = url.LastIndexOf(' ', host);
                url = "https://" + url.Substring(start + 1).Trim();
            }

            Match m = ShareWeb.Match(url);
            if (!m.Success) m = WI.Match(url);
            if (!m.Success) m = MI.Match(url);
            if (!m.Success) m = LinkIdQuery.Match(url);
            if (!m.Success)
            {
                // /w/<id> 形态要排除 /w/i/ 已处理与页面名。
                foreach (Match cand in WPlain.Matches(url))
                {
                    string id = cand.Groups[1].Value;
                    if (id == "i" || id == "login" || id == "shareweb")
                        continue;
                    m = cand;
                    break;
                }
            }
            if (!m.Success)
            {
                // 末段 ≥8 位字母数字兜底。
                string path = url;
                int q = path.IndexOfAny(new[] { '?', '#' });
                if (q >= 0) path = path.Substring(0, q);
                m = Tail.Match(path);
            }
            if (!m.Success)
                return false;
            linkId = m.Groups[1].Value;

            Match pm = PwdQuery.Match(url);
            if (pm.Success)
                passcode = pm.Groups[1].Value;
            else
            {
                Match cm = PwdCn.Match(text ?? "");
                if (cm.Success)
                    passcode = cm.Groups[1].Value;
            }
            return true;
        }
    }
}