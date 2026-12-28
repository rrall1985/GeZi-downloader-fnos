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

namespace GeZi.Providers.Tianyi
{
    /// <summary>
    /// 天翼分享链接识别（纯函数，可离线测；规则与上游 v2.5.0
    /// <c>PanUrlParser</c> 的天翼分支一致）。
    /// <para>
    /// 天翼分享码不在 <c>/s/</c> 路径里，而在 query 的 <c>?code=</c>
    /// 或 <c>/t/{code}</c> 路径里；访问码在 <c>accessCode</c> 键。
    /// ⚠️ <c>code</c> 是分享 ID 本身，绝不能交给通用提取码正则抢走 ——
    /// 这正是它必须单独成支的原因。协调者接入时在共享
    /// <c>PanUrlParser</c> 里加天翼 host 分支并委托到这里即可。
    /// </para>
    /// </summary>
    public static class TianyiShareUrlParser
    {
        private static readonly Regex TianyiHost =
            new Regex(@"^(?:[\w-]+\.)*189\.cn$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CodeQuery =
            new Regex(@"[?&]code=([A-Za-z0-9]+)", RegexOptions.Compiled);

        private static readonly Regex CodePath =
            new Regex(@"/t/([A-Za-z0-9]+)", RegexOptions.Compiled);

        private static readonly Regex AccessCodeQuery =
            new Regex(@"[?&]accessCode=([A-Za-z0-9]{1,16})", RegexOptions.Compiled);

        // 分享文案里的访问码（"访问码：abcd"）。负向后顾防分享码本身含这些字。
        private static readonly Regex AccessCodeCn = new Regex(
            @"(?<![/A-Za-z0-9])(?:提取码|提取碼|访问码|訪問碼|密码|密碼|口令)\s*[=:：]?\s*([A-Za-z0-9]{1,16})",
            RegexOptions.Compiled);

        private static readonly Regex UrlInText =
            new Regex(@"https?://[^\s""'<>，。；、）】]+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>host 是否属于天翼（*.189.cn，挡 189.cn.evil.com 伪装）。</summary>
        public static bool IsTianyiHost(string host)
        {
            return !string.IsNullOrEmpty(host) && TianyiHost.IsMatch(host.Trim());
        }

        /// <summary>
        /// 从链接或整段分享文案里解析天翼分享引用；识别不出返回 null。
        /// </summary>
        public static PanShareRef TryParse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;

            string url = ExtractUrl(text.Trim());
            if (url == null)
                return null;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return null;
            if (!IsTianyiHost(uri.Host))
                return null;

            // 分享码：先 query ?code=，再 /t/{code}（含 hash 路由 #/t/{code}，
            // AbsoluteUri 带 fragment，正则能一并命中）。
            var m = CodeQuery.Match(uri.AbsoluteUri);
            if (!m.Success)
                m = CodePath.Match(uri.AbsoluteUri);
            if (!m.Success)
                return null;

            string passcode = "";
            var pa = AccessCodeQuery.Match(uri.Query);
            if (pa.Success)
                passcode = pa.Groups[1].Value;
            if (passcode.Length == 0)
            {
                var pc = AccessCodeCn.Match(text);
                if (pc.Success)
                    passcode = pc.Groups[1].Value;
            }

            return new PanShareRef
            {
                Kind = PanKind.Tianyi,
                ShareId = m.Groups[1].Value,
                Passcode = passcode,
                StartFid = "0",
                RawUrl = url,
            };
        }

        private static string ExtractUrl(string text)
        {
            var m = UrlInText.Match(text);
            if (m.Success)
                return m.Value.TrimEnd('.', ',', ';', ')', ']', '}');

            // 没有协议头时按域名特征补一个（用户常直接粘 cloud.189.cn/...）。
            if (text.IndexOf("189.cn", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string first = text.Split(new[] { ' ', '\t', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries)[0];
                return "https://" + first.TrimEnd('.', ',', ';', ')', ']', '}');
            }
            return null;
        }
    }
}
