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

namespace GeZi.Providers.Pan115
{
    /// <summary>
    /// 115 登录态失败分类（移植自上游 v2.5.0 PanLoginClassifier.Pan115：
    /// 401 / 990001 才算失效，提取码错、风控、限流都不算）。
    /// <para>
    /// 判据顺序与 Shared/PanLoginState.cs 的四家 Classify 完全一致
    /// （先挡风控/超时/网络/限流，再看 HTTP 状态与业务码，最后才看文本），
    /// 只是 fnOS 的 Classify 是 private、且还没有 Pan115 入口，
    /// 所以先在本目录内自洽实现；整合时协调者可把本类逻辑并入
    /// PanLoginClassifier.FromPan115Exception 后删除本文件。
    /// </para>
    /// </summary>
    internal static class Pan115LoginClassifier
    {
        private static readonly string[] ExpiredCodes = { "401", "990001" };

        public static PanLoginState FromException(Exception ex)
        {
            return Classify(PanLoginFailure.FromException(ex));
        }

        public static PanLoginState Classify(PanLoginFailure f)
        {
            const string panName = "115网盘";
            if (f == null)
                return PanLoginState.Unknown(panName + "：没有拿到失败原因");

            string msg = f.Message ?? "";

            // ① 先把「显然不是凭据问题」的挡掉，顺序不能反。
            if (f.IsCaptcha || PanLoginText.HasAny(msg, PanLoginText.CaptchaMarkers))
                return PanLoginState.Unknown(panName + "要求验证码/风控校验，暂时无法判定登录态");

            if (f.IsTimeout || PanLoginText.HasAny(msg, PanLoginText.TimeoutMarkers))
                return PanLoginState.NetworkUnreachable(panName + "校验超时，网络慢或连不上服务端");

            if (f.IsNetwork)
                return PanLoginState.NetworkUnreachable(panName + "网络异常，连不上服务端");

            if (f.IsRateLimited || PanLoginText.HasAny(msg, PanLoginText.RateLimitMarkers))
                return PanLoginState.Unknown(panName + "请求过于频繁（限流），稍后重试");

            // ② HTTP 状态码
            int? http = f.HttpStatus;
            if (http.HasValue)
            {
                if (http.Value == 401)
                    return PanLoginState.Expired(panName + "返回 401：凭据已被服务端拒绝");
                if (http.Value == 412)
                    return PanLoginState.Unknown(panName + "返回 412（风控拦截），不能据此判定登录失效");
                if (http.Value == 403)
                {
                    if (PanLoginText.HasAnyCode(f.Code, ExpiredCodes))
                        return PanLoginState.Expired(panName + "返回 403 且错误码指明令牌无效");
                    return PanLoginState.Unknown(panName + "返回 403（权限/风控），不能据此判定登录失效");
                }
                if (http.Value == 429 || http.Value >= 500)
                    return PanLoginState.Unknown(panName + "服务端限流或临时故障（HTTP " + http.Value + "）");
            }

            // ③ 业务状态码（HTTP 200 + status/code 401）
            int? business = PanLoginText.AsInt(f.BusinessStatus);
            if (business.HasValue)
            {
                if (business.Value == 401)
                    return PanLoginState.Expired(panName + "业务码 401：凭据已被服务端拒绝");
                if (business.Value == 412)
                    return PanLoginState.Unknown(panName + "业务码 412（风控拦截），不能据此判定登录失效");
            }

            // ④ 明确的作废错误码（115 的 990001 未登录）
            if (PanLoginText.HasAnyCode(f.Code, ExpiredCodes))
                return PanLoginState.Expired(panName + "错误码 " + f.Code + "：凭据已作废");

            // ⑤ 最后才看文本，只认「服务端明确说凭据无效」的固定说法。
            if (PanLoginText.HasAny(msg, PanLoginText.ExpiredMarkers))
                return PanLoginState.Expired(msg);

            return PanLoginState.Unknown(string.IsNullOrEmpty(msg)
                ? panName + "校验失败，原因未知"
                : panName + "校验未通过：" + msg);
        }
    }
}
