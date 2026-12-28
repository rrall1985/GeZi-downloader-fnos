// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 移植自上游 GeZi-downloader v2.5.0 的 C139 Provider，适配 fnOS/.NET 10。

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.Shared;

namespace GeZi.Providers.C139
{
    /// <summary>139 的 <see cref="PanKind"/> 与展示名（枚举值 4，与上游一致）。</summary>
    public static class C139Kind
    {
        public const PanKind Value = PanKind.C139;
        public const string DisplayName = "移动云盘";
    }

    /// <summary>
    /// 分享转存取链能力（上游 IPanShareSaver 的等价接口，暂放 C139 目录；
    /// 接入时建议移入 GeZi.Providers.Shared 与其它家共用）。
    /// 139 默认走 dlFromOutLinkV3 免转存，转存是免转存失败时的兜底路线。
    /// </summary>
    public interface IPanShareSaver
    {
        Task<IReadOnlyList<DownloadLink>> SaveShareAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default);
    }

    /// <summary>清理历史遗留临时转存目录（上游 IPanLegacyTempCleaner 等价接口，暂放 C139 目录）。</summary>
    public interface IPanLegacyTempCleaner
    {
        Task<int> PurgeLegacyTempFoldersAsync(CancellationToken cancel = default);
    }

    /// <summary>139 能力声明（与上游 PanProviderRegistry.CapabilitiesOf(C139) 一致）。</summary>
    public static class C139Capabilities
    {
        public static PanCapabilities Create()
        {
            return new PanCapabilities
            {
                TransferFree = true,
                NeedsCaptcha = false,
                NeedsSignature = true,
                SupportsPasscode = true,
                SupportsSubFolder = true,
                RequiresLogin = true,
                Note = "网页 Cookie 登录；分享走 dlFromOutLinkV3 免转存取链；直链为 OBS 预签名约 900 秒。",
            };
        }

        /// <summary>凭证输入提示（接入 PanProviderRegistry.CredentialHint 时用）。</summary>
        public const string CredentialHint = "网页登录 Cookie（yun.139.com，含 authorization）";
    }

    /// <summary>
    /// 139 错误中文化：所有抛给上层的消息都是中文且带状态/业务码，
    /// 非 JSON 响应也带 HTTP 状态码（与 0.0.10 四家口径一致）。
    /// 消息里绝不带 Cookie/token/直链原文。
    /// </summary>
    public static class C139Errors
    {
        /// <summary>HTTP 非 2xx → 中文异常（带状态码）。</summary>
        public static QuarkApiException FromHttpStatus(int status, string scene)
        {
            string what = string.IsNullOrEmpty(scene) ? "移动云盘请求" : scene;
            string hint;
            if (status == 401)
                hint = "登录态已被服务端拒绝，请重新登录移动云盘";
            else if (status == 403)
                hint = "被服务端拒绝（权限或风控），稍后重试或重新登录";
            else if (status == 404)
                hint = "接口或资源不存在，链接可能已失效";
            else if (status == 408)
                hint = "请求超时，稍后重试";
            else if (status == 429)
                hint = "请求过于频繁（限流），稍后重试";
            else if (status >= 500)
                hint = "移动云盘服务端故障，稍后重试";
            else
                hint = "请求失败";
            return new QuarkApiException(
                what + "失败（HTTP " + status + "）：" + hint, null, null, status);
        }

        /// <summary>响应不是 JSON / 解不开 → 中文异常（带 HTTP 状态码，不臆测登录失效）。</summary>
        public static QuarkApiException FromNonJson(int status, string scene)
        {
            string what = string.IsNullOrEmpty(scene) ? "移动云盘" : scene;
            string hint = status == 401
                ? "登录态可能已过期，请重新登录移动云盘"
                : "服务端返回了非 JSON 内容，可能是网关拦截或临时故障，稍后重试";
            return new QuarkApiException(
                what + "响应不是 JSON（HTTP " + status + "）：" + hint,
                status == 401 ? "401" : null, null, status);
        }

        /// <summary>业务码非成功 → 中文异常（服务端 desc 优先，附业务码）。</summary>
        public static QuarkApiException FromBusinessCode(string code, string desc, int httpStatus, string scene)
        {
            string what = string.IsNullOrEmpty(scene) ? "移动云盘请求" : scene;
            if (C139Rules.IsPasscodeError(code))
                return new PasscodeRequiredException(
                    "该分享需要提取码，或提取码不正确，请确认后重试", null, code, null)
                { HttpStatus = httpStatus };
            if (C139Rules.IsConstructError(code))
                return new QuarkApiException(
                    what + "失败（业务码 " + code + "）：请求构造被服务端拒绝"
                    + "（设备/渠道头不完整），不是登录失效，稍后重试或反馈问题",
                    code, null, httpStatus);
            if (C139Rules.IsLoginExpiredCode(code))
                return new QuarkApiException(
                    what + "失败（业务码 " + code + "）：登录态已失效，请重新登录移动云盘"
                    + (string.IsNullOrEmpty(desc) ? "" : "（" + desc + "）"),
                    code, null, httpStatus);
            string msg = string.IsNullOrEmpty(desc)
                ? what + "失败（业务码 " + (code ?? "未知") + "）"
                : what + "失败：" + desc + "（业务码 " + (code ?? "未知") + "）";
            return new QuarkApiException(msg, code, null, httpStatus);
        }
    }

    /// <summary>
    /// 139 登录态分类（上游 PanLoginClassifier.FromC139Exception 的等价实现，
    /// 暂放 C139 目录；接入时建议并入 Shared/PanLoginState.cs）。
    /// 只有服务端明确拒绝凭据（失效业务码集合 / HTTP 401）才判 Expired；
    /// 04000005 是缺渠道头、9530 是请求构造错误，都不算失效。
    /// </summary>
    public static class C139LoginClassifier
    {
        public static PanLoginState FromException(Exception ex)
        {
            return Classify(PanLoginFailure.FromException(ex));
        }

        public static PanLoginState Classify(PanLoginFailure f)
        {
            if (f == null)
                return PanLoginState.Unknown("移动云盘：没有拿到失败原因");
            string code = f.Code == null ? null : f.Code.ToString();
            string msg = f.Message ?? "";

            if (f.IsTimeout)
                return PanLoginState.NetworkUnreachable("移动云盘校验超时，网络慢或连不上服务端");
            if (f.IsNetwork)
                return PanLoginState.NetworkUnreachable("移动云盘网络异常，连不上服务端");
            if (f.IsCaptcha)
                return PanLoginState.Unknown("移动云盘要求验证码/风控校验，暂时无法判定登录态");
            if (f.IsRateLimited)
                return PanLoginState.Unknown("移动云盘请求过于频繁（限流），稍后重试");

            if (C139Rules.IsConstructError(code) || code == "04000005")
                return PanLoginState.Unknown(
                    "移动云盘请求构造被拒（业务码 " + code + "），不能据此判定登录失效");
            if (C139Rules.IsLoginExpiredCode(code))
                return PanLoginState.Expired(
                    "移动云盘业务码 " + code + "：凭据已被服务端拒绝，请重新登录");

            int? http = f.HttpStatus;
            if (http.HasValue)
            {
                if (http.Value == 401)
                    return PanLoginState.Expired("移动云盘返回 401：凭据已被服务端拒绝，请重新登录");
                if (http.Value == 403)
                    return PanLoginState.Unknown("移动云盘返回 403（权限/风控），不能据此判定登录失效");
                if (http.Value == 429 || http.Value >= 500)
                    return PanLoginState.Unknown("移动云盘服务端限流或临时故障（HTTP " + http.Value + "）");
            }

            return PanLoginState.Unknown(string.IsNullOrEmpty(msg)
                ? "移动云盘校验失败，原因未知"
                : "移动云盘校验未通过：" + msg);
        }
    }
}
