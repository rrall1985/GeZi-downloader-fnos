// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 移植自上游 GeZi-downloader v2.5.0 的 C139 Provider，适配 fnOS/.NET 10。

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace GeZi.Providers.C139
{
    /// <summary>139 登录态解析（纯函数）：Cookie → Authorization → 账号。</summary>
    public static class C139Identity
    {
        private static readonly Regex AccountPattern = new Regex(@"^\+?\d{6,20}$", RegexOptions.Compiled);

        /// <summary>Cookie 串 → 字典：键忽略大小写、值 URL 解码并过滤控制字符。</summary>
        public static Dictionary<string, string> ParseCookies(string cookieHeader)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(cookieHeader))
                return dict;
            foreach (string part in cookieHeader.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = part.Substring(0, eq).Trim();
                string val = part.Substring(eq + 1).Trim();
                if (key.Length == 0 || dict.ContainsKey(key))
                    continue;
                try { val = Uri.UnescapeDataString(val); }
                catch { /* 值不是合法编码：原样保留 */ }
                var sb = new StringBuilder(val.Length);
                foreach (char c in val)
                    if (c >= 0x20 && c != 0x7f)
                        sb.Append(c);
                dict[key] = sb.ToString();
            }
            return dict;
        }

        public static string BuildAuthorization(string account, string authToken)
        {
            string raw = "pc:" + (account ?? "") + ":" + (authToken ?? "");
            return "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
        }

        /// <summary>从 Cookie 解析出可用 Authorization；两条来源都没有返回 false。</summary>
        public static bool TryResolveAuthorization(Dictionary<string, string> cookies, out string authorization)
        {
            authorization = "";
            if (cookies == null)
                return false;
            string direct;
            if (cookies.TryGetValue("authorization", out direct)
                && direct.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                authorization = direct;
                return true;
            }
            string token, encAccount;
            if (cookies.TryGetValue("auth_token", out token)
                && cookies.TryGetValue("ORCHES-I-ACCOUNT-ENCRYPT", out encAccount)
                && !string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(encAccount))
            {
                string account = DecodeBase64Utf8(encAccount);
                if (account != null && AccountPattern.IsMatch(account.Trim()))
                {
                    authorization = BuildAuthorization(account.Trim(), token);
                    return true;
                }
            }
            return false;
        }

        /// <summary>Authorization → 完整手机号（转存/分享取链必需）；解不出返回空串。</summary>
        public static string ExtractAccount(string authorization)
        {
            if (string.IsNullOrEmpty(authorization))
                return "";
            string b64 = authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)
                ? authorization.Substring(6).Trim()
                : authorization.Trim();
            string raw = DecodeBase64Utf8(b64);
            if (raw == null)
                return "";
            string[] parts = raw.Split(':');
            return parts.Length >= 2 ? parts[1] : "";
        }

        /// <summary>展示昵称：脱敏号优先，其次 Login_UserNumber，最后手机号。</summary>
        public static string NickOf(Dictionary<string, string> cookies)
        {
            if (cookies == null)
                return "";
            string v;
            if (cookies.TryGetValue("ORCHES-I-ACCOUNT-SIMPLIFY", out v) && !string.IsNullOrEmpty(v))
                return v;
            if (cookies.TryGetValue("Login_UserNumber", out v) && !string.IsNullOrEmpty(v))
                return v;
            string auth;
            return TryResolveAuthorization(cookies, out auth) ? ExtractAccount(auth) : "";
        }

        /// <summary>
        /// 把响应 Set-Cookie 合并进现有 Cookie 字典（凭据续期：服务端轮换
        /// auth_token/skey 时跟上）。只接受非空新值：空值/删除指令绝不覆盖
        /// 已有登录态（与 PanCredential.MergeNonEmptyFrom 同口径）。
        /// 返回实际变化的键名（不含值，可安全打日志）。
        /// </summary>
        public static List<string> MergeSetCookies(
            Dictionary<string, string> cookies, IEnumerable<string> setCookieHeaders)
        {
            var changed = new List<string>();
            if (cookies == null || setCookieHeaders == null)
                return changed;
            foreach (string header in setCookieHeaders)
            {
                if (string.IsNullOrEmpty(header))
                    continue;
                // Set-Cookie: name=value; Path=/; Expires=... —— 只取第一段。
                string first = header.Split(';')[0];
                int eq = first.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = first.Substring(0, eq).Trim();
                string val = first.Substring(eq + 1).Trim();
                if (key.Length == 0 || val.Length == 0)
                    continue;
                try { val = Uri.UnescapeDataString(val); }
                catch { /* 值不是合法编码：原样保留 */ }
                string old;
                if (cookies.TryGetValue(key, out old)
                    && string.Equals(old, val, StringComparison.Ordinal))
                    continue;
                cookies[key] = val;
                changed.Add(key);
            }
            return changed;
        }

        /// <summary>Cookie 字典 → Cookie 头串（续期后回写持久化用）。</summary>
        public static string BuildCookieHeader(Dictionary<string, string> cookies)
        {
            if (cookies == null || cookies.Count == 0)
                return "";
            var sb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in cookies)
            {
                if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value))
                    continue;
                if (sb.Length > 0)
                    sb.Append("; ");
                sb.Append(kv.Key).Append('=').Append(kv.Value);
            }
            return sb.ToString();
        }

        private static string DecodeBase64Utf8(string b64)
        {
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            }
            catch
            {
                return null;
            }
        }
    }
}