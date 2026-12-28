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

namespace GeZi.Providers.PikPak
{
    /// <summary>
    /// PikPak 分享链接识别（纯函数，可离线测）。
    /// <para>
    /// 形态：<c>https://mypikpak.com/s/{share_id}</c>，提取码在
    /// <c>?pass_code=xxxx</c>（注意不是四家通用的 pwd=；上游
    /// PanUrlParser 的提取码正则已含 pass_code，fnOS 版尚无 PikPak
    /// 域名与该参数——宿主接入 PanUrlParser 时照此补，或直接调本类）。
    /// 也认整段分享文案（链接 + 「提取码：xxxx」）与无协议头的裸域名。
    /// 域名用 host 全匹配判断，避免 mypikpak.com.evil.com 伪装。
    /// </para>
    /// </summary>
    public static class PikPakShareLink
    {
        private static readonly Regex HostRe = new Regex(
            @"^(?:[\w-]+\.)*mypikpak\.com$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ShareIdRe = new Regex(
            @"/s/([A-Za-z0-9_-]{4,64})", RegexOptions.Compiled);
        private static readonly Regex PasscodeQueryRe = new Regex(
            @"[?&](?:pass_code|passcode|pwd|password|code)=([A-Za-z0-9]{1,16})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex PasscodeCnRe = new Regex(
            @"(?<![/A-Za-z0-9])(?:提取码|提取碼|密码|密碼|访问码|訪問碼|分享码|口令)\s*[=:：]?\s*([A-Za-z0-9]{1,16})",
            RegexOptions.Compiled);

        /// <summary>是否为 PikPak 分享链接文本（不保证分享有效，只判形态）。</summary>
        public static bool LooksLikeShareLink(string text)
        {
            return TryParse(text) != null;
        }

        /// <summary>
        /// 从粘贴文本解析分享引用；不是 PikPak 分享时返回 null。
        /// Kind 填 <see cref="PanKind.PikPak"/>（宿主须先在 PanKind 枚举
        /// 增加该成员，见交付报告的接入点说明）。
        /// </summary>
        public static PanShareRef TryParse(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            string url = ExtractFirstUrl(text);
            if (string.IsNullOrEmpty(url))
                return null;
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return null;
            if (!HostRe.IsMatch(uri.Host ?? ""))
                return null;
            var m = ShareIdRe.Match(uri.AbsolutePath ?? "");
            if (!m.Success)
                return null;

            var result = new PanShareRef
            {
                Kind = PanKind.PikPak,
                ShareId = m.Groups[1].Value,
                RawUrl = text,
            };
            var pm = PasscodeQueryRe.Match(uri.Query ?? "");
            if (pm.Success)
                result.Passcode = pm.Groups[1].Value;
            else
            {
                var cn = PasscodeCnRe.Match(text);
                if (cn.Success)
                    result.Passcode = cn.Groups[1].Value;
            }
            return result;
        }

        private static string ExtractFirstUrl(string text)
        {
            var m = Regex.Match(text, @"https?://[^\s""'<>，。；、）】]+",
                RegexOptions.IgnoreCase);
            if (m.Success)
                return m.Value.TrimEnd('.', ',', ';', ')', ']', '}');
            var bare = Regex.Match(text,
                @"(?:[\w-]+\.)*mypikpak\.com/[^\s""'<>，。；、）】]+",
                RegexOptions.IgnoreCase);
            if (bare.Success)
                return "https://" + bare.Value.TrimEnd('.', ',', ';', ')', ']', '}');
            return null;
        }
    }
}
