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
using System.Text.RegularExpressions;

namespace GeZi.Providers.Pan115
{
    /// <summary>115 粘贴登录识别结果。</summary>
    public sealed class Pan115PasteResult
    {
        /// <summary>规范化后的 Cookie 串（UID/CID/SEID 在前，其余键跟随）；没识别到为空串。</summary>
        public string Cookie = "";

        public bool HasUid;
        public bool HasCid;
        public bool HasSeid;

        /// <summary>UID/CID/SEID 三件套齐全。</summary>
        public bool Complete
        {
            get { return HasUid && HasCid && HasSeid; }
        }

        /// <summary>中文提示；齐全时为空串。</summary>
        public string Warning = "";
    }

    /// <summary>
    /// 115 粘贴登录自动识别（纯函数，可离线测）。
    /// <para>
    /// 上游 v2.5.0 的 115 登录只有内嵌网页登录（WebView 抓 Cookie）与
    /// 手动粘贴 Cookie 两条路，账密登录因 RSA 加密密码 + 验证码未实现，
    /// 也没有纯协议扫码轮询。fnOS 是无头 Web 服务、没有内嵌 WebView，
    /// 所以等价路线是「用户在浏览器登录 115.com 后粘贴 Cookie，
    /// 这里自动识别」——与夸克/UC 的粘贴检查、迅雷的粘贴识别同口径。
    /// </para>
    /// <para>
    /// 认四种粘贴形态：① 整串 Cookie；② 请求头转储里的
    /// <c>Cookie: …</c> 行；③ curl 的 <c>-H 'cookie: …'</c> / <c>-b '…'</c>；
    /// ④ DevTools「Copy as fetch」等文本里散落的 UID=/CID=/SEID= 片段。
    /// 识别结果只保留键值对本身，属性段（path/domain/expires…）剔除。
    /// </para>
    /// <para>🚨 识别出的 Cookie 值绝不进日志；Warning 只说缺哪个键名。</para>
    /// </summary>
    public static class Pan115LoginPaste
    {
        private static readonly Regex CookieHeaderRe = new Regex(
            @"(?im)^\s*cookie\s*:\s*(.+)$", RegexOptions.Compiled);

        private static readonly Regex CurlCookieRe = new Regex(
            @"(?:-H|--header)\s+['""]cookie\s*:\s*([^'""]+)['""]|(?:-b|--cookie)\s+['""]([^'""]+)['""]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 散落片段兜底：只认三件套键名，值取到 ; / 空白 / 引号为止。
        private static readonly Regex SessionPairRe = new Regex(
            @"\b(UID|CID|SEID)\s*=\s*([^;\s""']+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static Pan115PasteResult Parse(string text)
        {
            var result = new Pan115PasteResult();
            if (string.IsNullOrWhiteSpace(text))
            {
                result.Warning = "未识别到 115 登录 Cookie（缺少 UID、CID 与 SEID），"
                    + "请在浏览器登录 115.com 后复制完整 Cookie 再粘贴。";
                return result;
            }

            string cookieText = ExtractCookieText(text);
            var session = new Pan115Session(cookieText);

            // 整串里没认出三件套时，再从原文里捞散落的 UID=/CID=/SEID= 片段
            // （例如只复制了 Application 面板里三行 name/value 拼的文本）。
            if (!session.HasSession || !session.IsComplete)
            {
                var found = new List<KeyValuePair<string, string>>();
                foreach (Match m in SessionPairRe.Matches(text))
                    found.Add(new KeyValuePair<string, string>(
                        m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.Trim()));
                if (found.Count > 0)
                {
                    var merged = new List<KeyValuePair<string, string>>();
                    foreach (var kv in Pan115Session.ParsePairs(cookieText))
                        merged.Add(kv);
                    foreach (var kv in found)
                        merged.Add(kv);
                    var parts = new List<string>();
                    foreach (var kv in merged)
                        parts.Add(kv.Key + "=" + kv.Value);
                    session = new Pan115Session(string.Join("; ", parts));
                }
            }

            result.HasUid = !string.IsNullOrEmpty(session.Get("UID"));
            result.HasCid = !string.IsNullOrEmpty(session.Get("CID"));
            result.HasSeid = !string.IsNullOrEmpty(session.Get("SEID"));

            if (result.HasUid || result.HasCid || result.HasSeid)
                result.Cookie = NormalizeOrder(session);

            if (!result.HasUid && !result.HasCid && !result.HasSeid)
                result.Warning = "未识别到 115 登录 Cookie（缺少 UID、CID 与 SEID），"
                    + "请确认复制的是登录 115.com 后的完整 Cookie。";
            else if (!result.HasUid)
                result.Warning = "Cookie 缺少 UID（账号标识），保存后无法使用；"
                    + "请复制登录后的完整 Cookie。";
            else if (!result.Complete)
            {
                var missing = new List<string>();
                if (!result.HasCid) missing.Add("CID");
                if (!result.HasSeid) missing.Add("SEID");
                result.Warning = "Cookie 缺少 " + string.Join(" 与 ", missing)
                    + "，登录态可能很快失效或无法取链；建议复制完整 Cookie。";
            }
            return result;
        }

        /// <summary>从粘贴文本里取出最像 Cookie 串的那一段。</summary>
        private static string ExtractCookieText(string text)
        {
            var m = CurlCookieRe.Match(text);
            if (m.Success)
                return (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();

            m = CookieHeaderRe.Match(text);
            if (m.Success)
                return m.Groups[1].Value.Trim().Trim('"', '\'');

            // 整段就是 Cookie 串（可能带首尾引号）
            return text.Trim().Trim('"', '\'');
        }

        /// <summary>UID/CID/SEID 排前面（规范大小写），其余键保持原序。</summary>
        private static string NormalizeOrder(Pan115Session session)
        {
            var parts = new List<string>();
            var emitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in new[] { "UID", "CID", "SEID" })
            {
                string v = session.Get(name);
                if (!string.IsNullOrEmpty(v))
                {
                    parts.Add(name + "=" + v);
                    emitted.Add(name);
                }
            }
            foreach (var kv in Pan115Session.ParsePairs(session.BuildCookieString()))
            {
                if (emitted.Contains(kv.Key) || string.IsNullOrEmpty(kv.Value))
                    continue;
                parts.Add(kv.Key + "=" + kv.Value);
                emitted.Add(kv.Key);
            }
            return string.Join("; ", parts);
        }
    }
}
