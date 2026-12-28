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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers.Shared;

namespace GeZi.Providers.PikPak
{
    /// <summary>
    /// PikPak 客户端（Bearer + 设备指纹 + captcha_sign），移植自上游 v2.5.0
    /// <c>PikPakClient</c> 并按 fnOS 四家口径适配：
    /// <list type="bullet">
    /// <item>分享解析：游客 GET /drive/v1/share 换 pass_code_token（根目录
    /// 分页跟随 next_page_token）；子目录走 share/detail（需登录），条目
    /// Fid 存祖先路径串，递归展开由共享 ShareTreeExpander 驱动。</item>
    /// <item>取直链：分享无免转存——restore 到 GeZi/t_* 临时目录、轮询任务、
    /// 对副本取 links["application/octet-stream"].url；StoredId=临时目录，
    /// 下载结束后由上层 CleanupStoredAsync 删除（取链后立即删会让 CDN
    /// 回源失败，与四家同一红线）。</item>
    /// <item>凭据：refresh_token 续期（响应轮换时经 CredentialChanged 通知
    /// 落盘）；网页令牌 ppw: 打包串用网页 client_id 续期，安卓令牌 pprt:
    /// 用安卓 client_id + secret。设备指纹生成后必须落盘复用。</item>
    /// <item>登录：纯协议账号密码（shield/captcha/init → auth/signin，
    /// 上游无短信/邮箱验证码路线；服务端要求人机验证时明确报错）。
    /// 粘贴 token 兜底见 <see cref="PikPakPasteParser"/>。</item>
    /// <item>代理：handler 走 NetworkOptions.ApplyTo（fnOS 设置页显式代理），
    /// 不另开体系；境外接口在代理为 none 时大概率不通，宿主应提示
    /// <see cref="PikPakConstants.ProxyHint"/>。</item>
    /// <item>凭据不进日志：诊断回调只带令牌指纹与无查询串的路径
    /// （pass_code_token 在查询串里，绝不原样记录）。</item>
    /// </list>
    /// </summary>
    public sealed class PikPakClient : IPanProvider, IPanLoginStateSource
    {
        /// <summary>网络异常（超时/连接失败）时回调，宿主据此提示代理问题。参数为异常消息（不含凭据）。</summary>
        public static Action<string> NetworkFailed;

        /// <summary>令牌诊断日志（指纹/耗时/错误码，不含令牌原文），宿主可挂到日志。</summary>
        public static Action<string> Diag;

        private static DateTime _lastNetworkFailedNotifyUtc = DateTime.MinValue;

        private readonly HttpClient _http;
        private readonly HttpMessageHandler _handler;
        private readonly string _apiBase;
        private readonly string _userBase;
        private readonly PikPakProtocol.Credential _cred;
        private string _accessToken = "";
        private DateTime _accessExpiresAt = DateTime.MinValue;
        private string _userId = "";
        private string _nick = "";
        private string _avatarUrl = "";
        private string _lastError = "";
        private PanLoginState _loginState = PanLoginState.Unknown("尚未校验");
        private readonly SemaphoreSlim _refreshGate = new SemaphoreSlim(1, 1);
        private readonly Dictionary<string, string> _shareTokens =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly object _shareTokenLock = new object();
        private bool _disposed;

        /// <summary>凭据变化（refresh_token 轮换）时触发，宿主取 CurrentRefreshToken + DeviceId 落盘。</summary>
        public event Action CredentialChanged;

        /// <param name="refreshToken">pprt:/ppw: 打包串或裸 refresh_token。</param>
        /// <param name="deviceId">已保存的设备指纹；空则生成新的（须落盘复用）。</param>
        /// <param name="apiBase">业务 API 根（默认官方；自测指向 mock）。</param>
        /// <param name="userBase">账号 API 根（默认官方；自测指向 mock）。</param>
        public PikPakClient(string refreshToken, string deviceId,
            string apiBase = null, string userBase = null)
            : this(refreshToken, deviceId, apiBase, userBase, null)
        {
        }

        /// <summary>自测注入 fake handler（InternalsVisibleTo GeZi.SelfTest），免 loopback 网络。</summary>
        internal PikPakClient(string refreshToken, string deviceId,
            string apiBase, string userBase, HttpMessageHandler handlerOverride)
        {
            _cred = PikPakProtocol.UnpackCredential(refreshToken, deviceId);
            _userId = _cred.Sub ?? "";
            _apiBase = string.IsNullOrEmpty(apiBase)
                ? PikPakConstants.ApiBase : apiBase.TrimEnd('/');
            _userBase = string.IsNullOrEmpty(userBase)
                ? PikPakConstants.UserBase : userBase.TrimEnd('/');
            if (handlerOverride != null)
            {
                _handler = handlerOverride;
            }
            else
            {
                var handler = new HttpClientHandler
                {
                    UseCookies = false,
                    AllowAutoRedirect = false,
                    AutomaticDecompression =
                        DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    MaxConnectionsPerServer = 16,
                };
                // fnOS 代理体系：设置页显式代理（http/socks5/system/none）统一注入。
                NetworkOptions.ApplyTo(handler);
                _handler = handler;
            }
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };
            NotifyDiag("初始化：类型=" + (_cred.WebClient ? "ppw(网页)" : "pprt/裸")
                + " rt=" + PikPakProtocol.Fingerprint(_cred.RefreshToken)
                + " dev=" + PikPakProtocol.ShortId(_cred.DeviceId)
                + " capLen=" + (_cred.CaptchaToken ?? "").Length);
        }

        public PanKind Kind { get { return PanKind.PikPak; } }
        public string DisplayName { get { return "PikPak"; } }
        public PanCapabilities Capabilities { get { return PikPakConstants.Capabilities(); } }
        public bool IsLoggedIn { get { return !string.IsNullOrEmpty(_cred.RefreshToken); } }
        public string AccountName { get { return _nick; } }
        public string AccountId { get { return _userId; } }
        public string AvatarUrl { get { return _avatarUrl; } }
        public string LastError { get { return _lastError; } }
        public PanLoginState LoginState { get { return _loginState; } }

        /// <summary>设备指纹（登录/构造时生成后应永久保存进配置）。</summary>
        public string DeviceId { get { return _cred.DeviceId; } }

        /// <summary>
        /// 当前凭据打包串（续期轮换后为新串；调用方负责落盘）。
        /// 网页令牌保留 ppw: 四段，避免写回后丢 client 身份/设备。
        /// </summary>
        public string CurrentRefreshToken
        {
            get
            {
                var snapshot = new PikPakProtocol.Credential
                {
                    RefreshToken = _cred.RefreshToken,
                    DeviceId = _cred.DeviceId,
                    Sub = !string.IsNullOrEmpty(_cred.Sub) ? _cred.Sub : _userId,
                    CaptchaToken = _cred.CaptchaToken,
                    WebClient = _cred.WebClient,
                };
                return PikPakProtocol.PackCredential(snapshot);
            }
        }

        private void RaiseCredentialChanged()
        {
            try
            {
                var handler = CredentialChanged;
                if (handler != null)
                    handler();
            }
            catch
            {
                // 订阅方落盘失败不能炸掉请求流程。
            }
        }

        private static void NotifyDiag(string msg)
        {
            try
            {
                var cb = Diag;
                if (cb != null)
                    cb(msg);
            }
            catch
            {
                // 诊断回调失败不影响请求本身。
            }
        }

        private static void NotifyNetworkFailed(Exception ex)
        {
            try
            {
                var cb = NetworkFailed;
                if (cb == null)
                    return;
                DateTime now = DateTime.UtcNow;
                if (now - _lastNetworkFailedNotifyUtc < TimeSpan.FromSeconds(60))
                    return;
                _lastNetworkFailedNotifyUtc = now;
                cb(ex == null ? "" : ex.Message);
            }
            catch
            {
                // 诊断回调失败不影响请求本身。
            }
        }

        private async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage req, CancellationToken cancel)
        {
            try
            {
                return await _http.SendAsync(req, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NotifyNetworkFailed(ex);
                throw;
            }
        }

        private static async Task<HttpResponseMessage> SendStaticAsync(
            HttpClient http, HttpRequestMessage req, CancellationToken cancel)
        {
            try
            {
                return await http.SendAsync(req, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                NotifyNetworkFailed(ex);
                throw;
            }
        }

        // ---------------- 续期 / captcha ----------------

        private async Task RefreshAsync(CancellationToken cancel)
        {
            await _refreshGate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                if (!string.IsNullOrEmpty(_accessToken) && DateTime.UtcNow < _accessExpiresAt)
                    return;
                if (string.IsNullOrEmpty(_cred.RefreshToken))
                    throw new QuarkApiException("PikPak 未登录，请先登录", "401");
                string oldRt = _cred.RefreshToken;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var req = new HttpRequestMessage(HttpMethod.Post, _userBase + "/v1/auth/token");
                var tokenBody = new Dictionary<string, object>
                {
                    { "client_id", _cred.WebClient
                        ? PikPakConstants.WebClientId : PikPakConstants.ClientId },
                    { "grant_type", "refresh_token" },
                    { "refresh_token", _cred.RefreshToken },
                };
                // 网页 client 不带 client_secret（上游口径）。
                if (!_cred.WebClient)
                    tokenBody["client_secret"] = PikPakConstants.ClientSecret;
                req.Content = new StringContent(
                    PanJson.Serialize(tokenBody), Encoding.UTF8, "application/json");
                AddBaseHeaders(req);
                using (HttpResponseMessage resp = await SendAsync(req, cancel).ConfigureAwait(false))
                {
                    object obj = PanJson.Deserialize(
                        await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    string at = PanJson.AsString(PanJson.Get(obj, "access_token"));
                    if (!resp.IsSuccessStatusCode || string.IsNullOrEmpty(at))
                    {
                        NotifyDiag("刷新失败：HTTP=" + (int)resp.StatusCode
                            + " 耗时=" + sw.ElapsedMilliseconds + "ms"
                            + " rt=" + PikPakProtocol.Fingerprint(oldRt)
                            + " client=" + (_cred.WebClient ? "web" : "android")
                            + " error=" + (PanJson.AsString(PanJson.Get(obj, "error")) ?? ""));
                        throw PikPakProtocol.ApiException(
                            obj, (int)resp.StatusCode, "PikPak 续期失败");
                    }
                    _accessToken = at;
                    // 续期响应可能轮换 refresh_token：跟上并通知落盘，
                    // 否则下次用旧串必败（旧令牌立即作废）。
                    string rotated = PanJson.AsString(PanJson.Get(obj, "refresh_token"));
                    bool changed = !string.IsNullOrEmpty(rotated)
                        && !string.Equals(rotated, oldRt, StringComparison.Ordinal);
                    if (!string.IsNullOrEmpty(rotated))
                        _cred.RefreshToken = rotated;
                    long exp = PanJson.AsLong(PanJson.Get(obj, "expires_in"));
                    if (exp <= 0) exp = 3600;
                    _accessExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(60, exp - 60));
                    _userId = PanJson.AsString(PanJson.Get(obj, "sub"))
                        ?? PanJson.AsString(PanJson.Get(obj, "user_id")) ?? _userId;
                    if (string.IsNullOrEmpty(_cred.Sub))
                        _cred.Sub = _userId;
                    NotifyDiag("刷新成功：HTTP=" + (int)resp.StatusCode
                        + " 耗时=" + sw.ElapsedMilliseconds + "ms"
                        + " 旧rt=" + PikPakProtocol.Fingerprint(oldRt)
                        + " 新rt=" + PikPakProtocol.Fingerprint(_cred.RefreshToken)
                        + " expires_in=" + exp);
                    if (changed)
                        RaiseCredentialChanged();
                }
            }
            finally
            {
                _refreshGate.Release();
            }
        }

        private void AddBaseHeaders(HttpRequestMessage req)
        {
            req.Headers.TryAddWithoutValidation("User-Agent",
                _cred.WebClient ? PikPakConstants.WebUa : PikPakConstants.Ua);
            req.Headers.TryAddWithoutValidation("X-Device-Id", _cred.DeviceId);
            req.Headers.TryAddWithoutValidation("X-Client-Id",
                _cred.WebClient ? PikPakConstants.WebClientId : PikPakConstants.ClientId);
            if (_cred.WebClient)
            {
                req.Headers.TryAddWithoutValidation("Origin", PikPakConstants.WebOrigin);
                req.Headers.TryAddWithoutValidation("Referer", PikPakConstants.WebReferer);
                req.Headers.TryAddWithoutValidation("X-Sdk-Version", "8.1.4");
                req.Headers.TryAddWithoutValidation("X-Protocol-Version", "301");
            }
        }

        private async Task EnsureCaptchaAsync(string action, CancellationToken cancel)
        {
            if (!string.IsNullOrEmpty(_cred.CaptchaToken))
                return;
            string ts = _cred.WebClient
                ? PikPakConstants.WebTimestamp
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
            var body = new Dictionary<string, object>
            {
                { "client_id", _cred.WebClient
                    ? PikPakConstants.WebClientId : PikPakConstants.ClientId },
                { "device_id", _cred.DeviceId },
                { "action", action },
                { "captcha_token", "" },
                { "meta", new Dictionary<string, object>
                    {
                        { "captcha_sign", _cred.WebClient
                            ? PikPakProtocol.WebCaptchaSign(_cred.DeviceId)
                            : PikPakProtocol.CaptchaSign(_cred.DeviceId, ts) },
                        { "user_id", _userId },
                        { "package_name", _cred.WebClient
                            ? PikPakConstants.WebPackage : PikPakConstants.PackageName },
                        { "client_version", _cred.WebClient
                            ? PikPakConstants.WebVersion : PikPakConstants.ClientVersion },
                        { "timestamp", ts },
                    } },
                // 官方就是缺 h 的 "ttps"，照抄；网页版 redirect_uri 不同。
                { "redirect_uri", _cred.WebClient
                    ? "https://mypikpak.com/loading"
                    : "ttps://api.mypikpak.com/v1/auth/callback" },
            };
            var req = new HttpRequestMessage(
                HttpMethod.Post, _userBase + "/v1/shield/captcha/init");
            req.Content = new StringContent(
                PanJson.Serialize(body), Encoding.UTF8, "application/json");
            AddBaseHeaders(req);
            if (!string.IsNullOrEmpty(_accessToken))
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _accessToken);
            using (HttpResponseMessage resp = await SendAsync(req, cancel).ConfigureAwait(false))
            {
                object obj = PanJson.Deserialize(
                    await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                string url = PanJson.AsString(PanJson.Get(obj, "url"));
                if (!string.IsNullOrEmpty(url))
                    throw new QuarkApiException(
                        "PikPak 要求人机验证，请在网页登录后重试或更换网络环境（代理出口）",
                        "captcha_required");
                _cred.CaptchaToken =
                    PanJson.AsString(PanJson.Get(obj, "captcha_token")) ?? "";
                if (string.IsNullOrEmpty(_cred.CaptchaToken)
                    && !resp.IsSuccessStatusCode)
                    throw PikPakProtocol.ApiException(
                        obj, (int)resp.StatusCode, "PikPak 验证码申请失败");
            }
        }

        private async Task<object> RequestAsync(HttpMethod method, string url, object body,
            string captchaAction, CancellationToken cancel, bool allowRetry = true)
        {
            await RefreshAsync(cancel).ConfigureAwait(false);
            await EnsureCaptchaAsync(captchaAction, cancel).ConfigureAwait(false);
            var req = new HttpRequestMessage(method, url);
            if (body != null)
                req.Content = new StringContent(
                    PanJson.Serialize(body), Encoding.UTF8, "application/json");
            AddBaseHeaders(req);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _accessToken);
            req.Headers.TryAddWithoutValidation("X-Captcha-Token", _cred.CaptchaToken);
            using (HttpResponseMessage resp = await SendAsync(req, cancel).ConfigureAwait(false))
            {
                object obj = PanJson.Deserialize(
                    await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                int status = (int)resp.StatusCode;
                string err = PanJson.AsString(PanJson.Get(obj, "error")) ?? "";
                long errCode = PanJson.AsLong(PanJson.Get(obj, "error_code"));
                // 诊断只记路径不记查询串（pass_code_token 在查询串里）。
                string safePath = SafePath(url);
                if (status == 401 || errCode == 4126
                    || err == "unauthenticated" || err == "invalid_grant")
                {
                    if (allowRetry)
                    {
                        NotifyDiag("请求返回 HTTP=" + status + " error=" + err
                            + "，清 access_token 重试一次：" + safePath);
                        _accessToken = "";
                        _accessExpiresAt = DateTime.MinValue;
                        return await RequestAsync(
                            method, url, body, captchaAction, cancel, false)
                            .ConfigureAwait(false);
                    }
                    NotifyDiag("请求仍失败：HTTP=" + status + " error=" + err
                        + " rt=" + PikPakProtocol.Fingerprint(_cred.RefreshToken)
                        + " path=" + safePath);
                    throw new QuarkApiException(
                        "PikPak 登录态已失效，请重新登录", "401", null, status);
                }
                if (err == "captcha_required" || err == "captcha_invalid"
                    || err == "captcha_token_invalid")
                {
                    if (allowRetry)
                    {
                        _cred.CaptchaToken = "";
                        return await RequestAsync(
                            method, url, body, captchaAction, cancel, false)
                            .ConfigureAwait(false);
                    }
                    throw new QuarkApiException(
                        "PikPak 验证码校验失败，请稍后重试或更换网络环境（代理出口）",
                        "captcha_invalid", null, status);
                }
                if (!resp.IsSuccessStatusCode)
                    throw PikPakProtocol.ApiException(obj, status, "PikPak 请求失败");
                return obj;
            }
        }

        private static string SafePath(string url)
        {
            Uri uri;
            if (Uri.TryCreate(url, UriKind.Absolute, out uri))
                return uri.AbsolutePath;
            int q = (url ?? "").IndexOf('?');
            return q >= 0 ? url.Substring(0, q) : (url ?? "");
        }

        // ---------------- 分享 ----------------

        private string ShareTokenKey(PanShareRef shareRef)
        {
            // 提取码参与键：换码后旧 pass_code_token 不能复用。键只在内存，不进日志。
            return (shareRef.ShareId ?? "") + "\n" + (shareRef.Passcode ?? "");
        }

        private async Task<object> GuestSharePageAsync(
            PanShareRef shareRef, string pageToken, int limit, CancellationToken cancel)
        {
            string url = _apiBase + "/drive/v1/share?share_id="
                + Uri.EscapeDataString(shareRef.ShareId)
                + "&limit=" + limit + "&thumbnail_size=SIZE_SMALL";
            if (shareRef.HasPasscode)
                url += "&pass_code=" + Uri.EscapeDataString(shareRef.Passcode);
            if (!string.IsNullOrEmpty(pageToken))
                url += "&page_token=" + Uri.EscapeDataString(pageToken);
            // 游客可访问：仅设备头，无 Bearer。
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            AddBaseHeaders(req);
            using (HttpResponseMessage resp = await SendAsync(req, cancel).ConfigureAwait(false))
            {
                object obj = PanJson.Deserialize(
                    await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                if (!resp.IsSuccessStatusCode)
                    throw PikPakProtocol.ApiException(
                        obj, (int)resp.StatusCode, "PikPak 分享打不开");
                return obj;
            }
        }

        private string RequireShareToken(PanShareRef shareRef, object firstPage)
        {
            string token = PanJson.AsString(PanJson.Get(firstPage, "pass_code_token")) ?? "";
            if (string.IsNullOrEmpty(token))
            {
                if (!shareRef.HasPasscode)
                    throw new PasscodeRequiredException(
                        "PikPak 分享需要提取码，请输入提取码后重试", null, "pass_code_required");
                throw new QuarkApiException(
                    "PikPak 分享提取码不正确，请核对后重试", "pass_code_invalid");
            }
            lock (_shareTokenLock)
                _shareTokens[ShareTokenKey(shareRef)] = token;
            return token;
        }

        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new ArgumentNullException("shareRef");
            bool rootLike = string.IsNullOrEmpty(parentFid) || parentFid == "0";
            if (rootLike)
            {
                // 根目录游客可列（不要求登录），分页跟随 next_page_token；
                // 同时缓存 pass_code_token 供子目录/转存使用。
                var all = new List<PanFileEntry>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                string pageToken = "";
                for (int page = 0; page < 100; page++)
                {
                    object obj = await GuestSharePageAsync(
                        shareRef, pageToken, 100, cancel).ConfigureAwait(false);
                    RequireShareToken(shareRef, obj);
                    foreach (var e in PikPakProtocol.MapShareFiles(
                        PanJson.Get(obj, "files"), ""))
                        if (seen.Add(e.Fid))
                            all.Add(e);
                    string next = PanJson.AsString(
                        PanJson.Get(obj, "next_page_token")) ?? "";
                    if (string.IsNullOrEmpty(next) || next == pageToken)
                        break;
                    pageToken = next;
                }
                return all;
            }

            string token;
            lock (_shareTokenLock)
                _shareTokens.TryGetValue(ShareTokenKey(shareRef), out token);
            if (string.IsNullOrEmpty(token))
            {
                object first = await GuestSharePageAsync(
                    shareRef, "", 1, cancel).ConfigureAwait(false);
                token = RequireShareToken(shareRef, first);
            }
            var list = new List<PanFileEntry>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            string detailPageToken = "";
            for (int page = 0; page < 100; page++)
            {
                string detail = _apiBase + "/drive/v1/share/detail?share_id="
                    + Uri.EscapeDataString(shareRef.ShareId)
                    + "&pass_code_token=" + Uri.EscapeDataString(token)
                    + "&parent_id=" + Uri.EscapeDataString(
                        PikPakProtocol.LastSegment(parentFid))
                    + "&limit=100&thumbnail_size=SIZE_SMALL";
                if (!string.IsNullOrEmpty(detailPageToken))
                    detail += "&page_token=" + Uri.EscapeDataString(detailPageToken);
                object res = await RequestAsync(HttpMethod.Get, detail, null,
                    "GET:/drive/v1/share/detail", cancel).ConfigureAwait(false);
                foreach (var e in PikPakProtocol.MapShareFiles(
                    PanJson.Get(res, "files"), parentFid))
                    if (seenIds.Add(e.Fid))
                        list.Add(e);
                string next = PanJson.AsString(
                    PanJson.Get(res, "next_page_token")) ?? "";
                if (string.IsNullOrEmpty(next) || next == detailPageToken)
                    break;
                detailPageToken = next;
            }
            return list;
        }

        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            try
            {
                object obj = await GuestSharePageAsync(
                    shareRef, "", 1, cancel).ConfigureAwait(false);
                if (string.IsNullOrEmpty(
                    PanJson.AsString(PanJson.Get(obj, "pass_code_token"))))
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Unknown,
                        Reason = "可能需要提取码，暂时判断不了",
                    };
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (QuarkApiException ex)
            {
                return ShareProbeClassifier.FromApiException(ex, DisplayName);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = "网络没通（境外接口需代理可达）：" + ex.Message,
                };
            }
        }

        // ---------------- 转存取链 ----------------

        private async Task<string> CreateFolderAsync(
            string parentId, string name, CancellationToken cancel)
        {
            object mk = await RequestAsync(HttpMethod.Post, _apiBase + "/drive/v1/files",
                new Dictionary<string, object>
                {
                    { "kind", "drive#folder" },
                    { "name", name },
                    { "parent_id", parentId ?? "" },
                }, "POST:/drive/v1/files", cancel).ConfigureAwait(false);
            string id = PanJson.AsString(PanJson.GetPath(mk, "file", "id"))
                ?? PanJson.AsString(PanJson.Get(mk, "id")) ?? "";
            if (string.IsNullOrEmpty(id))
                throw new QuarkApiException("PikPak 临时目录创建失败", "empty");
            return id;
        }

        private async Task<string> CreateTempFolderAsync(CancellationToken cancel)
        {
            string rootId = "";
            try
            {
                IReadOnlyList<QuarkFileEntry> root =
                    await ListOwnDirAsync("", cancel).ConfigureAwait(false);
                foreach (QuarkFileEntry e in root)
                {
                    if (e.IsDir && string.Equals(
                        e.Name, PikPakConstants.TempRootName, StringComparison.Ordinal))
                    {
                        rootId = e.Fid;
                        break;
                    }
                }
            }
            catch (QuarkApiException)
            {
                // 列根目录失败不阻断转存：下面仍会尝试建 GeZi。
            }
            if (string.IsNullOrEmpty(rootId))
                rootId = await CreateFolderAsync(
                    "", PikPakConstants.TempRootName, cancel).ConfigureAwait(false);
            string name = "t_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            return await CreateFolderAsync(rootId, name, cancel).ConfigureAwait(false);
        }

        /// <summary>转存路线别名（与上游 IPanShareSaver.SaveShareAsync 同义；fnOS 无该接口）。</summary>
        public Task<IReadOnlyList<DownloadLink>> SaveShareAsync(
            PanShareRef shareRef, IList<PanFileEntry> files,
            CancellationToken cancel = default)
        {
            return GetShareDownloadLinksAsync(shareRef, files, cancel);
        }

        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files,
            CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "分享取直链（需转存）");
            if (shareRef == null)
                throw new ArgumentNullException("shareRef");
            string token;
            lock (_shareTokenLock)
                _shareTokens.TryGetValue(ShareTokenKey(shareRef), out token);
            if (string.IsNullOrEmpty(token))
            {
                // 没先解析过分享也能取链：先游客换 pass_code_token。
                object first = await GuestSharePageAsync(
                    shareRef, "", 1, cancel).ConfigureAwait(false);
                token = RequireShareToken(shareRef, first);
            }

            List<string> ids, ancestors;
            PikPakProtocol.SplitRestoreIds(files, out ids, out ancestors);
            if (ids.Count == 0)
                throw new QuarkApiException("PikPak 未选中可转存的文件", "empty");

            string tempId = "";
            try
            {
                tempId = await CreateTempFolderAsync(cancel).ConfigureAwait(false);
                object restore = await RequestAsync(
                    HttpMethod.Post, _apiBase + "/drive/v1/share/restore",
                    new Dictionary<string, object>
                    {
                        { "share_id", shareRef.ShareId },
                        { "pass_code_token", token },
                        { "file_ids", ids },
                        { "ancestor_ids", ancestors },
                        { "parent_id", tempId },
                        { "specify_parent_id", true },
                    }, "POST:/drive/v1/share/restore", cancel).ConfigureAwait(false);
                string taskId = PanJson.AsString(
                    PanJson.Get(restore, "restore_task_id")) ?? "";
                if (!string.IsNullOrEmpty(taskId))
                {
                    bool done = false;
                    for (int i = 0; i < 60; i++)
                    {
                        object t = await RequestAsync(HttpMethod.Get,
                            _apiBase + "/drive/v1/tasks/" + Uri.EscapeDataString(taskId),
                            null, "GET:/drive/v1/tasks", cancel).ConfigureAwait(false);
                        string phase = PanJson.AsString(PanJson.Get(t, "phase"));
                        if (phase == "PHASE_TYPE_COMPLETE")
                        {
                            done = true;
                            break;
                        }
                        if (phase == "PHASE_TYPE_ERROR"
                            || phase == "PHASE_TYPE_CANCELED")
                            throw new QuarkApiException(
                                "PikPak 转存失败（任务状态 " + phase + "）", "restore");
                        await Task.Delay(1000, cancel).ConfigureAwait(false);
                    }
                    if (!done)
                        throw new QuarkApiException("PikPak 转存任务超时，请稍后重试", "timeout");
                }

                // 副本按「名字 + 大小」与源文件对应；同名同大小的多个源文件
                // 各占一个副本（副本 fid 去重，避免两条链指向同一副本）。
                var copies = new List<PanFileEntry>();
                var copyToSrc = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < 8; i++)
                {
                    IReadOnlyList<QuarkFileEntry> dir =
                        await ListOwnDirAsync(tempId, cancel).ConfigureAwait(false);
                    copies.Clear();
                    copyToSrc.Clear();
                    var usedCopy = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var f in files)
                    {
                        if (f == null || f.IsDir)
                            continue;
                        foreach (var d in dir)
                        {
                            if (d.IsDir || usedCopy.Contains(d.Fid))
                                continue;
                            if (d.Name == f.Name && (f.Size <= 0 || d.Size == f.Size))
                            {
                                usedCopy.Add(d.Fid);
                                copies.Add(new PanFileEntry
                                {
                                    Fid = d.Fid, Name = d.Name, Size = d.Size,
                                    IsDir = false, Token = d.Fid,
                                    Md5 = f.Md5, Sha1 = f.Sha1, Sha256 = f.Sha256,
                                });
                                copyToSrc[d.Fid] = f.Fid;
                                break;
                            }
                        }
                    }
                    if (copies.Count >= ids.Count)
                        break;
                    await Task.Delay(750, cancel).ConfigureAwait(false);
                }
                if (copies.Count < ids.Count)
                    throw new QuarkApiException(
                        "PikPak 转存副本未就绪（" + copies.Count + "/" + ids.Count
                        + "），请稍后重试", "notready");

                IReadOnlyList<DownloadLink> links =
                    await GetOwnDownloadLinksAsync(copies, cancel).ConfigureAwait(false);
                foreach (var l in links)
                {
                    string src;
                    if (!string.IsNullOrEmpty(l.Fid)
                        && copyToSrc.TryGetValue(l.Fid, out src))
                    {
                        l.StoredFileId = l.Fid;
                        l.Fid = src;
                    }
                    // 临时目录的生命周期跟下载任务走，终态时上层清理。
                    l.StoredId = tempId;
                }
                return links;
            }
            catch
            {
                if (!string.IsNullOrEmpty(tempId))
                {
                    try
                    {
                        await CleanupStoredAsync(
                            new List<string> { tempId }, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        // 转存失败时清理临时目录；清理失败不盖住原始错误。
                    }
                }
                throw;
            }
        }

        // ---------------- 自有网盘 ----------------

        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "取直链");
            var links = new List<DownloadLink>();
            if (files == null)
                return links;
            foreach (var f in files)
            {
                if (f == null)
                    continue;
                string fid = PikPakProtocol.LastSegment(f.Fid ?? "");
                object res = await RequestAsync(HttpMethod.Get,
                    _apiBase + "/drive/v1/files/" + Uri.EscapeDataString(fid)
                    + "?thumbnail_size=SIZE_SMALL", null,
                    PikPakProtocol.PathAction("GET", "/drive/v1/files/" + fid),
                    cancel).ConfigureAwait(false);
                string url = PikPakProtocol.PickDownloadUrl(res);
                if (string.IsNullOrEmpty(url))
                    throw new QuarkApiException(
                        "PikPak 未返回直链（文件可能已被删除或仍在处理）", "empty");
                var link = new DownloadLink
                {
                    Fid = f.Fid,
                    DownloadUrl = url,
                    Name = !string.IsNullOrEmpty(f.Name)
                        ? f.Name : PanJson.AsString(PanJson.Get(res, "name")),
                    Size = f.Size > 0 ? f.Size : PanJson.AsLong(PanJson.Get(res, "size")),
                    Md5 = f.Md5, Sha1 = f.Sha1, Sha256 = f.Sha256,
                };
                if (link.Md5 == null)
                    link.Md5 = PikPakProtocol.NullIfEmpty(
                        PanJson.AsString(PanJson.Get(res, "md5")));
                if (link.Sha1 == null)
                    link.Sha1 = PikPakProtocol.NullIfEmpty(
                        PanJson.AsString(PanJson.Get(res, "sha1")));
                if (link.Sha256 == null)
                    link.Sha256 = PikPakProtocol.NullIfEmpty(
                        PanJson.AsString(PanJson.Get(res, "sha256")));
                links.Add(link);
            }
            return links;
        }

        public async Task CleanupStoredAsync(
            IList<string> storedIds, CancellationToken cancel = default)
        {
            if (storedIds == null)
                return;
            foreach (string id in storedIds)
            {
                if (string.IsNullOrEmpty(id))
                    continue;
                await RequestAsync(HttpMethod.Delete,
                    _apiBase + "/drive/v1/files/" + Uri.EscapeDataString(id), null,
                    "DELETE:/drive/v1/files", cancel).ConfigureAwait(false);
            }
        }

        public async Task DeleteFilesAsync(
            IList<string> fileIds, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "删除网盘文件");
            if (fileIds == null || fileIds.Count == 0)
                return;
            await RequestAsync(HttpMethod.Post, _apiBase + "/drive/v1/files:batchTrash",
                new Dictionary<string, object> { { "ids", fileIds } },
                "POST:/drive/v1/files:batchTrash", cancel).ConfigureAwait(false);
        }

        /// <summary>清理旧版遗留的 GeZi临时转存_* 目录，返回清理个数（上游同名方法）。</summary>
        public async Task<int> PurgeLegacyTempFoldersAsync(
            CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
                return 0;
            IReadOnlyList<QuarkFileEntry> root;
            try
            {
                root = await ListOwnDirAsync("", cancel).ConfigureAwait(false);
            }
            catch (QuarkApiException)
            {
                return 0;
            }
            var ids = new List<string>();
            foreach (QuarkFileEntry e in root)
            {
                if (e.IsDir && !string.IsNullOrEmpty(e.Name)
                    && e.Name.StartsWith(
                        PikPakConstants.LegacyTempPrefix, StringComparison.Ordinal))
                    ids.Add(e.Fid);
            }
            if (ids.Count == 0)
                return 0;
            await CleanupStoredAsync(ids, cancel).ConfigureAwait(false);
            return ids.Count;
        }

        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "浏览我的网盘");
            var list = new List<QuarkFileEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string pid = (string.IsNullOrEmpty(parentId) || parentId == "0")
                ? "" : parentId;
            string pageToken = "";
            for (int page = 0; page < 100; page++)
            {
                string url = _apiBase + "/drive/v1/files?parent_id="
                    + Uri.EscapeDataString(pid)
                    + "&limit=500&thumbnail_size=SIZE_SMALL&with_audit=false"
                    + "&filters=" + Uri.EscapeDataString("{\"trashed\":{\"eq\":false}}");
                if (!string.IsNullOrEmpty(pageToken))
                    url += "&page_token=" + Uri.EscapeDataString(pageToken);
                object res = await RequestAsync(HttpMethod.Get, url, null,
                    "GET:/drive/v1/files", cancel).ConfigureAwait(false);
                foreach (object o in PanJson.AsArray(PanJson.Get(res, "files"))
                    ?? new object[0])
                {
                    var entry = PikPakProtocol.MapOwnEntry(o);
                    if (entry != null && seen.Add(entry.Fid))
                        list.Add(entry);
                }
                string next = PanJson.AsString(PanJson.Get(res, "next_page_token")) ?? "";
                if (string.IsNullOrEmpty(next) || next == pageToken)
                    break;
                pageToken = next;
            }
            return list;
        }

        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
                return new PanSpaceInfo();
            try
            {
                object res = await RequestAsync(HttpMethod.Get,
                    _apiBase + "/drive/v1/about", null,
                    "GET:/drive/v1/about", cancel).ConfigureAwait(false);
                object quota = PanJson.Get(res, "quota");
                return new PanSpaceInfo
                {
                    Total = PanJson.AsLong(PanJson.Get(quota, "limit")),
                    Used = PanJson.AsLong(PanJson.Get(quota, "usage")),
                };
            }
            catch (QuarkApiException ex)
            {
                _lastError = ex.Message;
                return new PanSpaceInfo();
            }
        }

        public async Task<(bool ok, string nick)> ValidateAsync(
            CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
            {
                _loginState = PanLoginState.Expired("没有 refresh_token，请先登录");
                _lastError = _loginState.Reason;
                return (false, "");
            }
            try
            {
                await RefreshAsync(cancel).ConfigureAwait(false);
                var req = new HttpRequestMessage(
                    HttpMethod.Get, _userBase + "/v1/user/me");
                AddBaseHeaders(req);
                req.Headers.TryAddWithoutValidation(
                    "Authorization", "Bearer " + _accessToken);
                using (HttpResponseMessage resp =
                    await SendAsync(req, cancel).ConfigureAwait(false))
                {
                    object obj = PanJson.Deserialize(
                        await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (!resp.IsSuccessStatusCode)
                        throw PikPakProtocol.ApiException(
                            obj, (int)resp.StatusCode, "PikPak 登录态校验失败");
                    _userId = PanJson.AsString(PanJson.Get(obj, "sub")) ?? _userId;
                    if (string.IsNullOrEmpty(_cred.Sub))
                        _cred.Sub = _userId;
                    _nick = PanJson.AsString(PanJson.Get(obj, "name"))
                        ?? PanJson.AsString(PanJson.Get(obj, "email"))
                        ?? _userId;
                    _avatarUrl = PanJson.AsString(PanJson.Get(obj, "picture"))
                        ?? PanJson.AsString(PanJson.Get(obj, "avatar"))
                        ?? PanJson.AsString(PanJson.Get(obj, "avatar_url")) ?? "";
                    _loginState = PanLoginState.Ok(_nick);
                    _lastError = "";
                    return (true, _nick);
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _loginState = PikPakProtocol.ClassifyLoginFailure(ex);
                _lastError = _loginState.Reason;
                NotifyDiag("校验失败：" + _lastError
                    + " rt=" + PikPakProtocol.Fingerprint(_cred.RefreshToken));
                return (false, "");
            }
        }

        // ---------------- 账号密码登录（纯协议） ----------------

        /// <summary>
        /// 账号 + 密码登录（静态，不依赖实例）：先 shield/captcha/init 拿
        /// captcha_token（url 非空 = 服务端要求人机验证，直接抛中文错误），
        /// 再 /v1/auth/signin 换 (refresh_token, sub)。
        /// 上游没有短信/邮箱验证码登录路线；「验证码」即此 shield 盾。
        /// 调用方须保存 refresh_token（打包 pprt:）与 deviceId 并永久复用。
        /// 密码只进请求体，绝不进日志/异常消息。
        /// </summary>
        /// <param name="userBase">账号 API 根（默认官方；自测指向 mock）。</param>
        public static Task<(string refreshToken, string sub)> LoginAsync(
            string username, string password, string deviceId,
            CancellationToken cancel = default, string userBase = null)
        {
            return LoginAsync(username, password, deviceId, cancel, userBase, null);
        }

        /// <summary>自测注入 fake handler 的登录重载。</summary>
        internal static async Task<(string refreshToken, string sub)> LoginAsync(
            string username, string password, string deviceId,
            CancellationToken cancel, string userBase,
            HttpMessageHandler handlerOverride)
        {
            if (string.IsNullOrWhiteSpace(username))
                throw new QuarkApiException("请输入 PikPak 账号（邮箱 / 手机号）", "empty");
            if (string.IsNullOrEmpty(password))
                throw new QuarkApiException("请输入 PikPak 密码", "empty");
            if (string.IsNullOrEmpty(deviceId))
                deviceId = PikPakProtocol.NewDeviceId();
            string baseUrl = string.IsNullOrEmpty(userBase)
                ? PikPakConstants.UserBase : userBase.TrimEnd('/');
            HttpMessageHandler handler = handlerOverride;
            if (handler == null)
            {
                var real = new HttpClientHandler
                {
                    UseCookies = false,
                    AllowAutoRedirect = false,
                    AutomaticDecompression =
                        DecompressionMethods.GZip | DecompressionMethods.Deflate,
                };
                NetworkOptions.ApplyTo(real);
                handler = real;
            }
            using (handler)
            using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) })
            {
                // ① 申请登录动作的 captcha_token。
                var initReq = new HttpRequestMessage(
                    HttpMethod.Post, baseUrl + "/v1/shield/captcha/init");
                initReq.Content = new StringContent(PanJson.Serialize(
                    new Dictionary<string, object>
                    {
                        { "client_id", PikPakConstants.ClientId },
                        { "device_id", deviceId },
                        { "action", "POST:https://user.mypikpak.com/v1/auth/signin" },
                        { "captcha_token", "" },
                        { "meta", new Dictionary<string, object>
                            {
                                { "username", username.Trim() },
                            } },
                    }), Encoding.UTF8, "application/json");
                AddStaticHeaders(initReq, deviceId);
                string captchaToken;
                using (HttpResponseMessage initResp =
                    await SendStaticAsync(http, initReq, cancel).ConfigureAwait(false))
                {
                    object initObj = PanJson.Deserialize(
                        await initResp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (!initResp.IsSuccessStatusCode)
                        throw PikPakProtocol.ApiException(
                            initObj, (int)initResp.StatusCode, "PikPak 验证码申请失败");
                    string verifyUrl = PanJson.AsString(PanJson.Get(initObj, "url"));
                    if (!string.IsNullOrEmpty(verifyUrl))
                        throw new QuarkApiException(
                            "PikPak 要求人机验证，请稍后重试或更换网络环境（代理出口）",
                            "captcha_required");
                    captchaToken = PanJson.AsString(
                        PanJson.Get(initObj, "captcha_token")) ?? "";
                }

                // ② 账密换令牌。
                var signinReq = new HttpRequestMessage(
                    HttpMethod.Post, baseUrl + "/v1/auth/signin");
                signinReq.Content = new StringContent(PanJson.Serialize(
                    new Dictionary<string, object>
                    {
                        { "client_id", PikPakConstants.ClientId },
                        { "client_secret", PikPakConstants.ClientSecret },
                        { "grant_type", "password" },
                        { "username", username.Trim() },
                        { "password", password },
                        { "captcha_token", captchaToken },
                    }), Encoding.UTF8, "application/json");
                AddStaticHeaders(signinReq, deviceId);
                using (HttpResponseMessage resp =
                    await SendStaticAsync(http, signinReq, cancel).ConfigureAwait(false))
                {
                    object obj = PanJson.Deserialize(
                        await resp.Content.ReadAsStringAsync().ConfigureAwait(false));
                    if (!resp.IsSuccessStatusCode)
                        throw PikPakProtocol.ApiException(
                            obj, (int)resp.StatusCode, "PikPak 登录失败");
                    string rt = PanJson.AsString(PanJson.Get(obj, "refresh_token"));
                    if (string.IsNullOrEmpty(rt))
                        throw new QuarkApiException(
                            "PikPak 登录未返回 refresh_token，请重试", "empty");
                    string sub = PanJson.AsString(PanJson.Get(obj, "sub")) ?? "";
                    NotifyDiag("账密登录成功：rt=" + PikPakProtocol.Fingerprint(rt)
                        + " dev=" + PikPakProtocol.ShortId(deviceId));
                    return (rt, sub);
                }
            }
        }

        private static void AddStaticHeaders(HttpRequestMessage req, string deviceId)
        {
            req.Headers.TryAddWithoutValidation("User-Agent", PikPakConstants.Ua);
            req.Headers.TryAddWithoutValidation("X-Device-Id", deviceId);
            req.Headers.TryAddWithoutValidation("X-Client-Id", PikPakConstants.ClientId);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _http.Dispose();
            _handler.Dispose();
            _refreshGate.Dispose();
        }
    }
}
