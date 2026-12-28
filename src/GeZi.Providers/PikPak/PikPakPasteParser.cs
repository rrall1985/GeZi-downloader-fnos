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
    /// <summary>PikPak 粘贴识别结果（字段为空表示没识别到；Warning 为中文提示）。</summary>
    public sealed class PikPakPasteResult
    {
        /// <summary>可直接落盘的凭据串（pprt:… 或 ppw:… 打包串）。</summary>
        public string PackedCredential = "";
        /// <summary>裸 refresh_token（不含前缀）。</summary>
        public string RefreshToken = "";
        /// <summary>设备指纹（识别到才有；没有则由客户端生成后落盘）。</summary>
        public string DeviceId = "";
        /// <summary>账号 sub（网页令牌打包时用）。</summary>
        public string Sub = "";
        /// <summary>captcha_token（网页令牌打包时用，可空）。</summary>
        public string CaptchaToken = "";
        /// <summary>true = 网页版令牌（须用网页 client_id 续期）。</summary>
        public bool WebClient;
        /// <summary>中文提示；识别完整时为空串。绝不回显令牌原文。</summary>
        public string Warning = "";

        public bool HasToken { get { return RefreshToken.Length > 0; } }
    }

    /// <summary>
    /// PikPak 手动粘贴登录态的自动识别（纯函数，可离线测）——账号密码登录
    /// 之外的兜底路线，与四家的 LoginPasteParser 同口径，但按任务约定
    /// 放在 PikPak 目录内，不改共享文件。
    /// <para>
    /// 认这些形态（用户从浏览器/其它工具复制来的往往不是单个 token）：
    /// ① 本程序的打包串 <c>pprt:…</c> / <c>ppw:…|…|…|…</c>；
    /// ② 网页版 localStorage 的 <c>credentials_&lt;clientId&gt;</c> JSON
    ///    （含 refresh_token / sub，键名带网页 client_id 时判为网页令牌）；
    /// ③ <c>refresh_token=…</c> / <c>"refresh_token":"…"</c> 键值串，
    ///    顺带抠 device_id / captcha_token / sub；
    /// ④ 整段就是一个裸 token（无空格、无等号的长串）。
    /// </para>
    /// <para>
    /// ⚠️ 网页令牌与安卓令牌的 client_id 不同、不能混刷：能判定来源时
    /// 必须标 <see cref="PikPakPasteResult.WebClient"/> 并打包成 ppw: 串，
    /// 否则续期必败还会被误判「登录失效」。判定不了来源的裸 token 按
    /// 安卓路线处理并在 Warning 里说明。
    /// </para>
    /// </summary>
    public static class PikPakPasteParser
    {
        private static readonly Regex RefreshTokenRe = new Regex(
            @"refresh_token\s*[""']?\s*[:=]\s*[""']?([A-Za-z0-9_\-\.+/=]{8,})",
            RegexOptions.IgnoreCase);
        private static readonly Regex DeviceIdRe = new Regex(
            @"(?:device_id|deviceid|x-device-id)\s*[""']?\s*[:=]\s*[""']?([A-Za-z0-9_\-]{8,64})",
            RegexOptions.IgnoreCase);
        private static readonly Regex CaptchaRe = new Regex(
            @"(?:x-captcha-token|captcha_token|captchaToken)\s*[""']?\s*[:=]\s*[""']?([^;""'\s,}]+)",
            RegexOptions.IgnoreCase);
        private static readonly Regex SubRe = new Regex(
            @"""sub""\s*:\s*""([^""]+)""", RegexOptions.IgnoreCase);
        // 裸 token：整段无空白/等号/分号的长串（refresh_token 形态不固定，只做宽松判据）。
        private static readonly Regex BareTokenRe = new Regex(
            @"^[A-Za-z0-9_\-\.+/=]{16,}$");

        public static PikPakPasteResult Parse(string text)
        {
            var result = new PikPakPasteResult();
            if (string.IsNullOrWhiteSpace(text))
            {
                result.Warning = "未识别到 PikPak 登录凭据：请粘贴 refresh_token，"
                    + "或改用账号密码登录。";
                return result;
            }
            string s = text.Trim();

            // ① 打包串原样认领（ppw: 自带设备/sub/captcha；pprt: 设备另抠）。
            if (s.StartsWith("ppw:", StringComparison.Ordinal)
                || s.StartsWith("pprt:", StringComparison.Ordinal))
            {
                // 打包串可能混在整段文本里：截到第一个空白为止。
                string packed = s.Split(new[] { ' ', '\t', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries)[0];
                var cred = PikPakProtocol.UnpackCredential(packed, "");
                result.RefreshToken = cred.RefreshToken;
                result.DeviceId = cred.DeviceId;
                result.Sub = cred.Sub;
                result.CaptchaToken = cred.CaptchaToken;
                result.WebClient = cred.WebClient;
                result.PackedCredential = PikPakProtocol.PackCredential(cred);
                if (!result.HasToken)
                    result.Warning = "打包凭据里没有 refresh_token，请重新复制或改用账号密码登录。";
                return result;
            }

            // ②③ 键值 / JSON 形态。
            var m = RefreshTokenRe.Match(s);
            if (m.Success)
                result.RefreshToken = m.Groups[1].Value.Trim().Trim('"', '\'', ',', ';');

            m = DeviceIdRe.Match(s);
            if (m.Success)
                result.DeviceId = m.Groups[1].Value.Trim();
            m = CaptchaRe.Match(s);
            if (m.Success)
                result.CaptchaToken = m.Groups[1].Value.Trim();
            m = SubRe.Match(s);
            if (m.Success)
                result.Sub = m.Groups[1].Value.Trim();

            // 网页来源判定：localStorage 键名 credentials_<网页clientId>，
            // 或文本里明确出现网页 client_id / mypikpak.com 来源标记。
            bool webHint = s.IndexOf("credentials_" + PikPakConstants.WebClientId,
                    StringComparison.Ordinal) >= 0
                || s.IndexOf(PikPakConstants.WebClientId, StringComparison.Ordinal) >= 0;

            // ④ 裸 token。
            if (!result.HasToken && BareTokenRe.IsMatch(s))
                result.RefreshToken = s;

            if (!result.HasToken)
            {
                result.Warning = "未识别到 PikPak refresh_token。请粘贴网页版 "
                    + "localStorage 里 credentials_* 的内容、refresh_token 本身，"
                    + "或改用账号密码登录。";
                return result;
            }

            result.WebClient = webHint;
            if (webHint)
            {
                if (string.IsNullOrEmpty(result.DeviceId))
                    result.DeviceId = PikPakProtocol.NewDeviceId();
                result.PackedCredential = PikPakProtocol.PackCredential(
                    new PikPakProtocol.Credential
                    {
                        RefreshToken = result.RefreshToken,
                        DeviceId = result.DeviceId,
                        Sub = result.Sub,
                        CaptchaToken = result.CaptchaToken,
                        WebClient = true,
                    });
                if (string.IsNullOrEmpty(result.CaptchaToken))
                    result.Warning = "已识别为网页版令牌；未带 captcha_token，"
                        + "首次请求时会自动申请，若服务端要求人机验证请在网页重新登录后重试。";
            }
            else
            {
                result.PackedCredential = "pprt:" + result.RefreshToken;
                result.Warning = "已按安卓客户端令牌处理；若这是网页版（mypikpak.com）"
                    + "的 refresh_token，续期会失败，请改粘贴 localStorage 里 "
                    + "credentials_* 的完整内容，或用账号密码登录。";
            }
            return result;
        }
    }
}
