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
using GeZi.Providers.Shared;

namespace GeZi.Providers.Tianyi
{
    /// <summary>
    /// 天翼登录态失败分类：把原始失败证据翻译成统一的
    /// <see cref="PanLoginState"/> 四档结论。
    /// <para>
    /// 判据与上游 v2.5.0 <c>PanLoginClassifier.Tianyi</c> 一致
    /// （会话失效码集合 + 401；3xx 已在客户端转成失效异常），
    /// 先放在 Tianyi 目录里自包含；协调者若把
    /// <c>FromTianyiException</c> 并入共享 <c>PanLoginClassifier</c>，
    /// 本类可随之删除、客户端改调共享入口。
    /// </para>
    /// <para>
    /// 顺序不能反：验证码/超时/网络/限流先挡掉，绝不据此判失效；
    /// 只有服务端明确说凭据无效（401/3xx/失效码）才判 Expired。
    /// </para>
    /// </summary>
    public static class TianyiLoginClassifier
    {
        // 天翼会话失效码（含官方拼写错误 AccessTokenHasExired，上游实测集合）。
        private static readonly string[] ExpiredCodes =
        {
            "InvalidSessionKey", "CommonInvalidSessionKey", "SafeAccessLoginTimeout",
            "InvalidAccessToken", "AccessTokenHasExpired", "AccessTokenHasExired",
            "FamilyAccessTokenInvalid", "UserNotLogin", "InvalidDeviceStatus",
        };

        public static PanLoginState FromException(Exception ex)
        {
            return Classify(PanLoginFailure.FromException(ex));
        }

        public static PanLoginState Classify(PanLoginFailure f)
        {
            const string panName = "天翼云盘";
            if (f == null)
                return PanLoginState.Unknown(panName + "：没有拿到失败原因");

            string msg = f.Message ?? "";

            if (f.IsCaptcha || ContainsAny(msg, "验证码", "captcha", "风控", "滑块", "人机验证"))
                return PanLoginState.Unknown(panName + "要求验证码/风控校验，暂时无法判定登录态");

            if (f.IsTimeout || ContainsAny(msg, "超时", "timed out", "timeout"))
                return PanLoginState.NetworkUnreachable(panName + "校验超时，网络慢或连不上服务端");

            if (f.IsNetwork)
                return PanLoginState.NetworkUnreachable(panName + "网络异常，连不上服务端");

            if (f.IsRateLimited || ContainsAny(msg, "限流", "请求过于频繁", "请求被拦截"))
                return PanLoginState.Unknown(panName + "请求过于频繁（限流），稍后重试");

            // 登录 IP 绑定：凭据本身没坏，但在这个出口下用不了，
            // 只能在与 fnOS 相同出口重新登录取 Cookie —— 按需重登处理，
            // 原因里说清是 IP 问题，避免用户以为账号被封。
            if (msg.IndexOf("check ip error", StringComparison.OrdinalIgnoreCase) >= 0
                || msg.IndexOf("登录 IP", StringComparison.Ordinal) >= 0)
                return PanLoginState.Expired(msg);

            int? http = f.HttpStatus;
            if (http.HasValue)
            {
                if (http.Value == 401 || (http.Value >= 300 && http.Value < 400))
                    return PanLoginState.Expired(panName + "会话已过期（HTTP " + http.Value
                        + "），请重新登录后更新 Cookie");
                if (http.Value == 403)
                    return PanLoginState.Unknown(panName + "返回 403（权限/风控），不能据此判定登录失效");
                if (http.Value == 412)
                    return PanLoginState.Unknown(panName + "返回 412（风控拦截），不能据此判定登录失效");
                if (http.Value == 429 || http.Value >= 500)
                    return PanLoginState.Unknown(panName + "服务端限流或临时故障（HTTP " + http.Value + "）");
            }

            string code = f.Code == null ? "" : f.Code.ToString();
            foreach (string expired in ExpiredCodes)
            {
                if (string.Equals(code, expired, StringComparison.OrdinalIgnoreCase))
                    return PanLoginState.Expired(panName + "会话已失效（" + code
                        + "），请重新登录后更新 Cookie");
            }

            if (ContainsAny(msg, "登录态已失效", "登录已失效", "登录态无效", "登录已过期",
                    "请重新登录", "未登录", "会话已过期", "会话已失效"))
                return PanLoginState.Expired(msg);

            return PanLoginState.Unknown(string.IsNullOrEmpty(msg)
                ? panName + "校验失败，原因未知"
                : panName + "校验未通过：" + msg);
        }

        private static bool ContainsAny(string s, params string[] markers)
        {
            if (string.IsNullOrEmpty(s))
                return false;
            foreach (string m in markers)
            {
                if (!string.IsNullOrEmpty(m)
                    && s.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }
    }
}
