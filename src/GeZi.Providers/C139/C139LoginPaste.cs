// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 移植自上游 GeZi-downloader v2.5.0 的 C139 Provider，适配 fnOS/.NET 10。

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace GeZi.Providers.C139
{
    /// <summary>139 粘贴登录态识别结果（字段为空表示没识别到）。</summary>
    public sealed class C139PasteResult
    {
        /// <summary>归一化后的 Cookie 串（可直接喂给 C139Client / 落盘）。</summary>
        public string Cookie = "";
        /// <summary>解析出的账号（完整手机号）；解不出为空串。</summary>
        public string Account = "";
        /// <summary>展示昵称（脱敏号优先）。</summary>
        public string Nick = "";
        public bool HasAuthorization;
        public bool HasAuthToken;
        public bool HasSkey;
        /// <summary>中文提示；齐全时为空串。</summary>
        public string Warning = "";
        /// <summary>是否具备可用登录态（能解析出 Authorization）。</summary>
        public bool Usable { get { return HasAuthorization && Cookie.Length > 0; } }
    }

    /// <summary>
    /// 139 手动粘贴登录态的自动识别（纯函数，可离线测）。
    /// <para>
    /// 上游 139 登录是内嵌 WebView 登录 yun.139.com 后抓 Cookie（无短信/扫码
    /// 纯协议路线）；fnOS 没有 WebView，等价路线是用户在浏览器登录后粘贴，
    /// 这里负责把各种粘贴形态认出来：
    /// ① 整串 Cookie（含 authorization=Basic … 或 auth_token + ORCHES-I-ACCOUNT-ENCRYPT）；
    /// ② 请求头转储（Cookie: … / Authorization: Basic … 多行）；
    /// ③ 裸 Basic 凭据（"Basic xxx" 或 authorization 值本身）；
    /// ④ auth_token=… 与手机号分开粘贴（拼不出账号时给出中文提示）。
    /// 识别只做形态判断，不发请求；真伪由 C139Client.ValidateAsync 校验。
    /// </para>
    /// </summary>
    public static class C139LoginPaste
    {
        private static readonly Regex BasicRe = new Regex(
            @"Basic\s+([A-Za-z0-9+/=]{8,})", RegexOptions.IgnoreCase);
        private static readonly Regex AuthTokenRe = new Regex(
            @"auth_token\s*[:=]\s*([^;\s""']+)", RegexOptions.IgnoreCase);
        private static readonly Regex PhoneRe = new Regex(@"(?<!\d)(1\d{10})(?!\d)");

        public static C139PasteResult Parse(string text)
        {
            var result = new C139PasteResult();
            if (string.IsNullOrWhiteSpace(text))
            {
                result.Warning = "未识别到移动云盘登录态：请粘贴登录 yun.139.com 后的完整 Cookie。";
                return result;
            }
            string s = text.Trim();

            // 请求头转储：逐行剥 "Cookie:" / "Authorization:" 前缀后拼回。
            var cookies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawLine in s.Split('\n'))
            {
                string line = rawLine.Trim().TrimEnd('\r');
                if (line.Length == 0)
                    continue;
                int colon = line.IndexOf(':');
                string head = colon > 0 ? line.Substring(0, colon).Trim() : "";
                if (string.Equals(head, "cookie", StringComparison.OrdinalIgnoreCase))
                {
                    MergeInto(cookies, C139Identity.ParseCookies(line.Substring(colon + 1)));
                }
                else if (string.Equals(head, "authorization", StringComparison.OrdinalIgnoreCase))
                {
                    string val = line.Substring(colon + 1).Trim();
                    if (val.Length > 0)
                        cookies["authorization"] = val;
                }
                else if (line.IndexOf('=') > 0 && line.IndexOf(';') >= 0)
                {
                    MergeInto(cookies, C139Identity.ParseCookies(line));
                }
                else if (line.IndexOf('=') > 0 && !line.StartsWith("Basic", StringComparison.OrdinalIgnoreCase))
                {
                    // 单个 name=value（auth_token=… / skey=… 等）。
                    MergeInto(cookies, C139Identity.ParseCookies(line));
                }
            }
            // 整段就是一串 Cookie（无换行）时上面的逐行逻辑已覆盖；这里兜底再并一次。
            if (cookies.Count == 0 && s.IndexOf('=') > 0)
                MergeInto(cookies, C139Identity.ParseCookies(s));

            // 裸 Basic 凭据：整段或散落在文本里，且 Cookie 里还没有 authorization。
            string existing;
            if (!cookies.TryGetValue("authorization", out existing)
                || !existing.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                Match bm = BasicRe.Match(s);
                if (bm.Success && C139Identity.ExtractAccount("Basic " + bm.Groups[1].Value).Length > 0)
                    cookies["authorization"] = "Basic " + bm.Groups[1].Value;
            }

            // auth_token 与手机号分开粘贴：有 token 没账号时，认文本里的手机号拼 Authorization。
            string token;
            bool hasToken = cookies.TryGetValue("auth_token", out token) && token.Length > 0;
            string auth;
            bool hasAuth = C139Identity.TryResolveAuthorization(cookies, out auth);
            if (!hasAuth && hasToken)
            {
                Match pm = PhoneRe.Match(s);
                if (pm.Success)
                {
                    cookies["authorization"] =
                        C139Identity.BuildAuthorization(pm.Groups[1].Value, token);
                    hasAuth = C139Identity.TryResolveAuthorization(cookies, out auth);
                }
            }

            result.HasAuthToken = hasToken;
            string skey;
            result.HasSkey = cookies.TryGetValue("skey", out skey) && skey.Length > 0;
            result.HasAuthorization = hasAuth;
            result.Cookie = C139Identity.BuildCookieHeader(cookies);
            result.Account = hasAuth ? C139Identity.ExtractAccount(auth) : "";
            result.Nick = C139Identity.NickOf(cookies);

            if (!hasAuth)
            {
                result.Warning = hasToken
                    ? "识别到 auth_token，但缺少账号信息（ORCHES-I-ACCOUNT-ENCRYPT 或手机号），"
                      + "无法拼出登录凭据；请粘贴完整 Cookie。"
                    : "未识别到移动云盘登录态（缺少 authorization 或 auth_token）："
                      + "请登录 yun.139.com 后复制完整 Cookie 再粘贴。";
            }
            else if (!result.HasSkey)
            {
                result.Warning = "登录态可用，但缺少 skey，部分接口（容量/转存）可能受限；"
                    + "建议粘贴完整 Cookie。";
            }
            return result;
        }

        private static void MergeInto(
            Dictionary<string, string> target, Dictionary<string, string> source)
        {
            foreach (KeyValuePair<string, string> kv in source)
                if (!string.IsNullOrEmpty(kv.Value))
                    target[kv.Key] = kv.Value;
        }
    }
}
