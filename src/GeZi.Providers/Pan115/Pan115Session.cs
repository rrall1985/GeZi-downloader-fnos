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

namespace GeZi.Providers.Pan115
{
    /// <summary>
    /// 115 网页 Cookie 会话：解析 / 规范化 / Set-Cookie 续期合并 / 下载请求头。
    /// <para>
    /// 115 没有 refresh_token 一类可续期凭证，登录态就是网页 Cookie
    /// （关键三件套 UID/CID/SEID）。「续期」只能靠服务端在响应里下发的
    /// Set-Cookie 滚动更新同名 Cookie——这里只合并 UID/CID/SEID 的非空新值，
    /// 空值绝不覆盖（鉴权失败时服务端常下发空 Cookie，收下等于清空登录态，
    /// 与 PanCredential.MergeNonEmptyFrom 同口径）。
    /// </para>
    /// <para>🚨 Cookie 值只进请求头，绝不进日志 / 异常文案 / DTO。</para>
    /// </summary>
    public sealed class Pan115Session
    {
        // 保持插入顺序的键值表：规范化输出稳定，方便上层比对「凭据有没有变」。
        private readonly List<KeyValuePair<string, string>> _pairs =
            new List<KeyValuePair<string, string>>();

        public Pan115Session(string cookie)
        {
            foreach (var kv in ParsePairs(cookie))
                Set(kv.Key, kv.Value);
        }

        /// <summary>是否具备登录态判据（UID 非空，与上游 Pan115Client 一致）。</summary>
        public bool HasSession
        {
            get { return !string.IsNullOrEmpty(Get("UID")); }
        }

        /// <summary>UID/CID/SEID 是否齐全（粘贴登录的完整性判据）。</summary>
        public bool IsComplete
        {
            get
            {
                return !string.IsNullOrEmpty(Get("UID"))
                    && !string.IsNullOrEmpty(Get("CID"))
                    && !string.IsNullOrEmpty(Get("SEID"));
            }
        }

        /// <summary>账号稳定 id：UID 的下划线前段（UID 形如 &lt;uid&gt;_&lt;时间戳&gt;_&lt;签名&gt;）。</summary>
        public string UserId
        {
            get { return ExtractUid(Get("UID")); }
        }

        public string Get(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "";
            foreach (var kv in _pairs)
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            return "";
        }

        /// <summary>规范化 Cookie 串（"UID=…; CID=…; SEID=…"，其余键保持原序跟在后面）。</summary>
        public string BuildCookieString()
        {
            var parts = new List<string>();
            foreach (var kv in _pairs)
                if (!string.IsNullOrEmpty(kv.Value))
                    parts.Add(kv.Key + "=" + kv.Value);
            return string.Join("; ", parts);
        }

        private void Set(string name, string value)
        {
            for (int i = 0; i < _pairs.Count; i++)
            {
                if (string.Equals(_pairs[i].Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    // 保留首次出现的键名大小写（UID/CID/SEID 的规范写法）
                    _pairs[i] = new KeyValuePair<string, string>(_pairs[i].Key, value ?? "");
                    return;
                }
            }
            _pairs.Add(new KeyValuePair<string, string>(name, value ?? ""));
        }

        /// <summary>
        /// 合并响应 Set-Cookie 里的续期值。只认 UID/CID/SEID 且值非空、
        /// 且不是 path 绑定的下载专用 Cookie（那种是 GuestCookie，
        /// 混进账号 Cookie 会污染后续 API 请求）。
        /// 返回是否发生了实际变化（上层据此回写持久化）。
        /// </summary>
        public bool MergeSetCookies(IEnumerable<string> setCookieHeaders)
        {
            if (setCookieHeaders == null)
                return false;
            bool changed = false;
            foreach (var raw in setCookieHeaders)
            {
                string name, value, path;
                if (!TryParseSetCookie(raw, out name, out value, out path))
                    continue;
                if (!IsSessionCookieName(name))
                    continue;
                if (string.IsNullOrEmpty(value))
                    continue;
                if (!string.IsNullOrEmpty(path) && path != "/")
                    continue;
                if (string.Equals(Get(name), value, StringComparison.Ordinal))
                    continue;
                Set(name, value);
                changed = true;
            }
            return changed;
        }

        internal static bool IsSessionCookieName(string name)
        {
            return string.Equals(name, "UID", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "CID", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "SEID", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 直链下载请求头（cookie/UA/referer，与上游 PanClientProfile 的
        /// Pan115 档案 + Download.Fetch 的 GuestCookie 优先逻辑一致）：
        /// Cookie 优先用取链响应下发的 path 绑定 GuestCookie（约 900 秒有效，
        /// CDN 只认这一条），没有才退回账号 Cookie；UA 必须是 115Browser；
        /// Referer 为 https://115.com/。
        /// 整合提示：DownloadManager.ApplyPanHeaders 对 Pan115 应按此注入，
        /// 且并发数不得超过 <see cref="GeZi.Core.Models.DownloadLink.MaxConnections"/>
        /// （直链 URL 的 c 参数，超过会 403「115 pmt 3-2」）。
        /// </summary>
        public static Dictionary<string, string> BuildDownloadHeaders(
            string guestCookie, string accountCookie)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "User-Agent", Pan115Constants.ClientUa },
                { "Referer", Pan115Constants.Referer },
                { "Origin", Pan115Constants.Origin },
                { "Accept", "*/*" },
            };
            string cookie = !string.IsNullOrEmpty(guestCookie) ? guestCookie : accountCookie;
            if (!string.IsNullOrEmpty(cookie))
                headers["Cookie"] = cookie;
            return headers;
        }

        /// <summary>从 UID 值里取账号 id（下划线前段）。</summary>
        public static string ExtractUid(string uidValue)
        {
            if (string.IsNullOrEmpty(uidValue))
                return "";
            string v = uidValue.Trim();
            int cut = v.IndexOf('_');
            return cut > 0 ? v.Substring(0, cut) : v;
        }

        /// <summary>
        /// 解析 Cookie 串为键值对（跳过 expires/path/domain 等属性名与空键）。
        /// 值里允许含 '='（只按第一个 '=' 切）。
        /// </summary>
        public static List<KeyValuePair<string, string>> ParsePairs(string cookie)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrWhiteSpace(cookie))
                return list;
            foreach (var part in cookie.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = part.Substring(0, eq).Trim();
                string value = part.Substring(eq + 1).Trim();
                if (key.Length == 0 || IsCookieAttributeName(key))
                    continue;
                list.Add(new KeyValuePair<string, string>(key, value));
            }
            return list;
        }

        internal static bool IsCookieAttributeName(string name)
        {
            return string.Equals(name, "expires", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "path", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "domain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "max-age", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "secure", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "httponly", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "samesite", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>解析一条 Set-Cookie 头：首段是 name=value，其余段找 path 属性。</summary>
        internal static bool TryParseSetCookie(string raw,
            out string name, out string value, out string path)
        {
            name = "";
            value = "";
            path = "";
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            string[] segments = raw.Split(';');
            string first = segments[0].Trim();
            int eq = first.IndexOf('=');
            if (eq <= 0)
                return false;
            name = first.Substring(0, eq).Trim();
            value = first.Substring(eq + 1).Trim();
            if (name.Length == 0 || IsCookieAttributeName(name))
                return false;
            for (int i = 1; i < segments.Length; i++)
            {
                string seg = segments[i].Trim();
                int e2 = seg.IndexOf('=');
                if (e2 <= 0)
                    continue;
                if (string.Equals(seg.Substring(0, e2).Trim(), "path",
                        StringComparison.OrdinalIgnoreCase))
                    path = seg.Substring(e2 + 1).Trim();
            }
            return true;
        }
    }
}
