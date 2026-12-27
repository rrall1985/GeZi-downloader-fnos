// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace GeZi.Providers.Shared
{
    /// <summary>迅雷粘贴识别结果（字段为空表示没识别到）。</summary>
    public sealed class XunleiPasteResult
    {
        public string PanToken = "";
        public string DeviceId = "";
        public string CaptchaToken = "";
        public bool HasPanToken { get { return PanToken.Length > 0; } }
    }

    /// <summary>夸克/UC Cookie 粘贴检查结果。</summary>
    public sealed class CookiePasteCheck
    {
        public bool HasPus;
        public bool HasPuus;
        public bool Complete { get { return HasPus && HasPuus; } }
        /// <summary>中文提示；齐全时为空串。</summary>
        public string Warning = "";
    }

    /// <summary>
    /// 手动粘贴登录态的自动识别（纯函数，可离线测）：
    /// 用户从浏览器复制的往往是整串 Cookie / 请求头，而不是单个 token。
    /// 与其让用户自己挑字段，不如在这里认出来：
    /// 迅雷认 pan_token / deviceid / x-captcha-token / Bearer / 裸 JWT；
    /// 夸克与 UC 检查 __pus / __puus 是否齐全并给出中文提示。
    /// </summary>
    public static class LoginPasteParser
    {
        private static readonly Regex PanTokenRe = new Regex(
            @"pan_token\s*=\s*([^;\s""']+)", RegexOptions.IgnoreCase);
        private static readonly Regex DeviceIdRe = new Regex(
            @"(?:deviceid|device_id)\s*=\s*([^;\s""']+)", RegexOptions.IgnoreCase);
        private static readonly Regex CaptchaRe = new Regex(
            @"(?:x-captcha-token|captcha_token|captchaToken)\s*[:=]\s*([^;\s""']+)",
            RegexOptions.IgnoreCase);
        private static readonly Regex BearerRe = new Regex(
            @"Bearer\s+([A-Za-z0-9_\-\.]+)", RegexOptions.IgnoreCase);
        private static readonly Regex JwtRe = new Regex(
            @"eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+");

        public static XunleiPasteResult ParseXunleiPaste(string text)
        {
            var result = new XunleiPasteResult();
            if (string.IsNullOrWhiteSpace(text))
                return result;
            string s = text.Trim();

            var m = PanTokenRe.Match(s);
            if (m.Success)
                result.PanToken = m.Groups[1].Value.Trim();
            if (result.PanToken.Length == 0)
            {
                m = BearerRe.Match(s);
                if (m.Success)
                    result.PanToken = m.Groups[1].Value.Trim();
            }
            if (result.PanToken.Length == 0)
            {
                // 整段就是一个裸 JWT（用户只复制了 token 本身）
                m = JwtRe.Match(s);
                if (m.Success && m.Value.Length >= s.Length - 8)
                    result.PanToken = m.Value;
                else if (m.Success && s.IndexOf('=') < 0 && s.IndexOf(';') < 0)
                    result.PanToken = m.Value;
            }

            m = DeviceIdRe.Match(s);
            if (m.Success)
                result.DeviceId = m.Groups[1].Value.Trim();

            m = CaptchaRe.Match(s);
            if (m.Success)
                result.CaptchaToken = m.Groups[1].Value.Trim();

            return result;
        }

        /// <summary>检查夸克/UC Cookie 串里 __pus / __puus 是否齐全（值非空才算有）。</summary>
        public static CookiePasteCheck CheckQuarkUcCookie(string cookie, string panName)
        {
            var check = new CookiePasteCheck();
            var map = ParseCookiePairs(cookie);
            string v;
            check.HasPus = map.TryGetValue("__pus", out v) && v.Length > 0;
            check.HasPuus = map.TryGetValue("__puus", out v) && v.Length > 0;
            string name = string.IsNullOrEmpty(panName) ? "该网盘" : panName;
            if (!check.HasPuus && !check.HasPus)
                check.Warning = "未识别到 " + name + " 登录 Cookie（缺少 __pus 与 __puus），"
                    + "请确认复制的是登录后的完整 Cookie，或改用扫码登录。";
            else if (!check.HasPuus)
                check.Warning = "Cookie 缺少 __puus（当前登录态），保存后可能无法使用；"
                    + "请复制完整 Cookie，或改用扫码登录。";
            else if (!check.HasPus)
                check.Warning = "Cookie 缺少 __pus（长效凭证），登录态数小时后会失效且无法自动续期；"
                    + "建议复制完整 Cookie，或改用扫码登录。";
            return check;
        }

        public static Dictionary<string, string> ParseCookiePairs(string cookie)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(cookie))
                return map;
            foreach (var part in cookie.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = part.Substring(0, eq).Trim();
                string value = part.Substring(eq + 1).Trim();
                if (key.Length > 0)
                    map[key] = value;
            }
            return map;
        }
    }
}
