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
using System.Text;
using System.Text.RegularExpressions;

namespace GeZi.Providers.Tianyi
{
    /// <summary>天翼粘贴识别结果。<see cref="Cookie"/> 为空表示没识别到可用登录态。</summary>
    public sealed class TianyiPasteResult
    {
        /// <summary>归一化后的 Cookie 串（<c>k=v; k=v</c>），可直接存进凭据。</summary>
        public string Cookie = "";

        /// <summary>是否含非空的 COOKIE_LOGIN_USER / LOGIN_USER。</summary>
        public bool HasLoginCookie;

        /// <summary>中文提示；识别成功且齐全时为空串。</summary>
        public string Warning = "";
    }

    /// <summary>
    /// 天翼手动粘贴登录态的自动识别（纯函数，可离线测）。
    /// <para>
    /// 上游 v2.5.0 天翼是「内嵌网页登录抓 Cookie + 手动粘贴 Cookie」，
    /// 没有扫码/短信纯协议；fnOS 没有内嵌窗口，等价路线就是粘贴识别。
    /// 用户实际粘进来的形态五花八门，这里认四种：
    /// ① 整串 Cookie（<c>COOKIE_LOGIN_USER=...; JSESSIONID=...</c>）；
    /// ② 请求头整行（<c>Cookie: COOKIE_LOGIN_USER=...</c>）；
    /// ③ curl 命令片段（<c>-H 'Cookie: ...'</c> / <c>-b '...'</c>）；
    /// ④ Set-Cookie 行（带 Domain/Path/Expires 等属性，属性会被剔掉）。
    /// </para>
    /// <para>
    /// 识别结果只保留普通 Cookie 对：剔除 Set-Cookie 属性
    /// （Domain/Path/Expires/Max-Age/HttpOnly/Secure/SameSite）、
    /// 剔除分享访问码 Cookie（<c>share_&lt;shareId&gt;</c>，那不是登录态，
    /// 留着只会把旧分享的访问码带进每次请求）、剔除空值对
    /// （服务端鉴权失败时会下发空值，收下等于清空登录态）。
    /// </para>
    /// </summary>
    public static class TianyiLoginPaste
    {
        private static readonly Regex CookieHeaderRe = new Regex(
            @"(?:^|[\r\n'""\s-])cookie\s*:\s*([^\r\n'""]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CurlCookieRe = new Regex(
            @"(?:-b|--cookie)\s+['""]([^'""]+)['""]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> AttributeNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "domain", "path", "expires", "max-age", "httponly",
                "secure", "samesite", "priority", "partitioned",
            };

        /// <summary>这串 Cookie 是否带非空的天翼登录 Cookie。</summary>
        public static bool HasLoginCookie(string cookie)
        {
            var map = ParsePairs(cookie);
            string v;
            return (map.TryGetValue(TianyiConstants.CookieLoginUser, out v) && v.Length > 0)
                   || (map.TryGetValue(TianyiConstants.CookieLoginUserAlt, out v) && v.Length > 0);
        }

        /// <summary>从任意粘贴文本里识别天翼登录 Cookie。</summary>
        public static TianyiPasteResult Parse(string text)
        {
            var result = new TianyiPasteResult();
            if (string.IsNullOrWhiteSpace(text))
            {
                result.Warning = "未识别到天翼云盘登录 Cookie（内容为空），"
                    + "请登录 cloud.189.cn 后复制完整 Cookie 再粘贴。";
                return result;
            }

            string candidate = ExtractCandidate(text.Trim());
            var pairs = ParsePairs(candidate);
            // 候选里没认出登录 Cookie 时，再拿全文兜底扫一遍
            // （用户可能把 Cookie 串和别的说明文字混在一起粘）。
            if (!HasLogin(pairs))
            {
                var whole = ParsePairs(text);
                if (HasLogin(whole))
                    pairs = whole;
            }

            var sb = new StringBuilder();
            foreach (var kv in pairs)
            {
                if (kv.Value.Length == 0)
                    continue;
                if (AttributeNames.Contains(kv.Key))
                    continue;
                if (kv.Key.StartsWith("share_", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (sb.Length > 0)
                    sb.Append("; ");
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }

            result.Cookie = sb.ToString();
            result.HasLoginCookie = HasLoginCookie(result.Cookie);
            if (!result.HasLoginCookie)
            {
                result.Cookie = "";
                result.Warning = "未识别到天翼云盘登录 Cookie（缺少 COOKIE_LOGIN_USER / LOGIN_USER），"
                    + "请确认复制的是登录 cloud.189.cn 后的完整 Cookie（F12 → Application → Cookies），"
                    + "且与 fnOS 走同一网络出口（天翼登录态绑定登录 IP）。";
            }
            return result;
        }

        private static bool HasLogin(Dictionary<string, string> map)
        {
            string v;
            return (map.TryGetValue(TianyiConstants.CookieLoginUser, out v) && v.Length > 0)
                   || (map.TryGetValue(TianyiConstants.CookieLoginUserAlt, out v) && v.Length > 0);
        }

        private static string ExtractCandidate(string text)
        {
            var m = CurlCookieRe.Match(text);
            if (m.Success)
                return m.Groups[1].Value.Trim();
            m = CookieHeaderRe.Match(text);
            if (m.Success)
                return m.Groups[1].Value.Trim();
            return text;
        }

        /// <summary>
        /// 解析 <c>k=v; k=v</c> 形态（多行 Set-Cookie 也按行拆）。
        /// 值里允许出现 <c>=</c>（只切第一个）；同名后到者覆盖先到者，
        /// 但空值不覆盖已有的非空值。
        /// </summary>
        internal static Dictionary<string, string> ParsePairs(string cookie)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(cookie))
                return map;
            foreach (string line in cookie.Split('\n'))
            {
                string s = line.Trim().TrimEnd('\r');
                if (s.StartsWith("Set-Cookie:", StringComparison.OrdinalIgnoreCase))
                    s = s.Substring("Set-Cookie:".Length).Trim();
                else if (s.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                    s = s.Substring("Cookie:".Length).Trim();
                foreach (string part in s.Split(';'))
                {
                    string t = part.Trim().Trim('\'', '"');
                    int eq = t.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    string key = t.Substring(0, eq).Trim();
                    string value = t.Substring(eq + 1).Trim().Trim('\'', '"');
                    // key 必须是合法 Cookie 名，挡住说明文字里的 "a = b" 误认。
                    if (!IsCookieName(key))
                        continue;
                    string existing;
                    if (value.Length == 0
                        && map.TryGetValue(key, out existing) && existing.Length > 0)
                        continue;
                    map[key] = value;
                }
            }
            return map;
        }

        private static bool IsCookieName(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > 64)
                return false;
            foreach (char c in key)
            {
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')
                    || (c >= '0' && c <= '9') || c == '_' || c == '-' || c == '.')
                    continue;
                return false;
            }
            return true;
        }
    }
}
