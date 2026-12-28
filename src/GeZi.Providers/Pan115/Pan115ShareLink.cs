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
using System.Text.RegularExpressions;
using GeZi.Core.Api;

namespace GeZi.Providers.Pan115
{
    /// <summary>
    /// 115 分享链接识别（纯函数，可离线测；移植自上游 v2.5.0 PanUrlParser
    /// 的 Pan115 分支，整合时由 PanUrlParser 转调或照抄正则）。
    /// <para>
    /// 认的形态：
    /// ① <c>https://115.com/s/{share_code}</c>（115cdn.com / 115rc.com /
    /// anxia.com 同理，子域不限）；
    /// ② 提取码在 <c>?password=xxxx</c>（也认 pwd/passcode）；
    /// ③ 口令形式 <c>https://115.com/{code}-{pwd}/</c>（code 以 sw 开头）；
    /// ④ hash 路由 <c>https://115.com/#/s/{share_code}</c>；
    /// ⑤ 整段分享文案（链接 + 「提取码：xxxx」）；
    /// ⑥ 无协议头粘贴（<c>115.com/s/xxxx</c>）。
    /// </para>
    /// <para>
    /// 整合提示：PanUrlParser 需新增 Pan115Host 域名判据（见
    /// <see cref="IsPan115Host"/>）、ExtractFirstUrl 的裸域名分支加
    /// 115.com|115cdn.com|115rc.com|anxia.com、DisplayNameOf 加
    /// Pan115 → "115网盘"。注意通用 ShareId 正则对 115 也能命中，
    /// 但口令形式与 hash 形式必须走本类，否则会误判/漏判。
    /// </para>
    /// </summary>
    public static class Pan115ShareLink
    {
        private static readonly Regex HostRe = new Regex(
            @"^(?:[\w-]+\.)*(?:115\.com|115cdn\.com|115rc\.com|anxia\.com)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 分享路径 /s/{share_code}（整段路径匹配，避免把别的 /s/ 误认）
        private static readonly Regex IdRe = new Regex(
            @"^/s/([A-Za-z0-9]+)/?$", RegexOptions.Compiled);

        // 口令形式 /{code}-{pwd}/（参考 YunX pan115CommandRegex）
        private static readonly Regex CommandRe = new Regex(
            @"^/(sw[A-Za-z0-9]{8,})-([A-Za-z0-9]{4,8})/?$", RegexOptions.Compiled);

        private static readonly Regex PasscodeQueryRe = new Regex(
            @"[?&](?:password|pwd|passcode|pass_code)=([A-Za-z0-9]{1,16})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 中文文案提取码；负向后顾防分享 ID 本身含「pwd1234」被误抢（与 PanUrlParser 同口径）
        private static readonly Regex PasscodeCnRe = new Regex(
            @"(?<![/A-Za-z0-9])(?:提取码|提取碼|密码|密碼|访问码|訪問碼|分享码|口令)\s*[=:：]?\s*([A-Za-z0-9]{1,16})",
            RegexOptions.Compiled);

        private static readonly Regex UrlRe = new Regex(
            @"https?://[^\s""'<>，。；、）】]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex BareUrlRe = new Regex(
            @"(?:[\w-]+\.)*(?:115\.com|115cdn\.com|115rc\.com|anxia\.com)/[^\s""'<>，。；、）】]+",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>按域名判断是不是 115（host 精确匹配，防 115.com.evil.com 伪装）。</summary>
        public static bool IsPan115Host(string host)
        {
            return !string.IsNullOrEmpty(host) && HostRe.IsMatch(host);
        }

        /// <summary>
        /// 从一段文本解析 115 分享引用；不是 115 分享链接返回 null。
        /// Kind 填建议枚举 <c>PanKind.Pan115</c>（=5，协调者整合时新增）。
        /// </summary>
        public static PanShareRef Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string url = ExtractFirstUrl(text);
            if (string.IsNullOrEmpty(url))
                return null;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return null;
            if (!IsPan115Host(uri.Host))
                return null;

            string shareId = null;
            string passcode = "";

            // hash 路由形态：#/s/{code}?password=xxxx —— fragment 里自带 query，
            // 匹配路径前先切掉，提取码再从 fragment 的 query 段取。
            string fragment = uri.Fragment.Length > 1 ? uri.Fragment.TrimStart('#') : "";
            string fragmentPath = fragment;
            string fragmentQuery = "";
            int fq = fragment.IndexOf('?');
            if (fq >= 0)
            {
                fragmentPath = fragment.Substring(0, fq);
                fragmentQuery = fragment.Substring(fq);
            }

            var m = IdRe.Match(uri.AbsolutePath);
            if (!m.Success && fragmentPath.Length > 0)
                m = IdRe.Match(fragmentPath);
            if (m.Success)
            {
                shareId = m.Groups[1].Value;
            }
            else
            {
                var c = CommandRe.Match(uri.AbsolutePath);
                if (!c.Success && fragmentPath.Length > 0)
                    c = CommandRe.Match(fragmentPath);
                if (!c.Success)
                    return null;
                shareId = c.Groups[1].Value;
                passcode = c.Groups[2].Value;
            }

            // 提取码优先级：口令形式自带 > 查询参数（含 hash 路由的）> 文案中文提取码
            if (string.IsNullOrEmpty(passcode))
            {
                var pm = PasscodeQueryRe.Match(uri.Query);
                if (!pm.Success && fragmentQuery.Length > 0)
                    pm = PasscodeQueryRe.Match(fragmentQuery);
                if (pm.Success)
                    passcode = pm.Groups[1].Value;
            }
            if (string.IsNullOrEmpty(passcode))
            {
                var cn = PasscodeCnRe.Match(text);
                if (cn.Success)
                    passcode = cn.Groups[1].Value;
            }

            return new PanShareRef
            {
                Kind = PanKind.Pan115,
                ShareId = shareId,
                Passcode = passcode,
                RawUrl = text,
            };
        }

        private static string ExtractFirstUrl(string text)
        {
            var m = UrlRe.Match(text);
            if (m.Success)
                return m.Value.TrimEnd('.', ',', ';', ')', ']', '}');

            var bare = BareUrlRe.Match(text);
            if (bare.Success)
                return "https://" + bare.Value.TrimEnd('.', ',', ';', ')', ']', '}');

            return null;
        }
    }
}
