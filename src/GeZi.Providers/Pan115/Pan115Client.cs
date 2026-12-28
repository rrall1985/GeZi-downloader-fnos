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
//
// 移植自上游 GeZi-downloader v2.5.0 src/GeZi.Providers/Pan115/Pan115Client.cs，
// 按 fnOS 现有四家（夸克/UC/阿里/迅雷）的口径适配：
// - JSON 一律走 PanJson（System.Text.Json 封装，形状与上游一致）；
//   非 JSON 响应抛带 HTTP 状态码的中文异常（与 0.0.10 分享解析口径一致）。
// - GetShareDownloadLinksAsync 内部走「转存优先、免转存兜底」
//   （与 fnOS 阿里/迅雷一致；上游 WPF 由 UI 层在 SaveShareAsync 与
//   免转存之间选路，fnOS 上层只调 GetShareDownloadLinksAsync）。
// - Set-Cookie 续期合并 + CredentialChanged 事件（与 UC 一致），
//   供上层把滚动更新的 UID/CID/SEID 回写持久化。
// - GuestCookie / MaxConnections 已按上游加进 Core DownloadLink
//   （0.0.13 整合），下载层直接读基类字段封顶并发/注入 Cookie。
// - IPanShareSaver / IPanLegacyTempCleaner 两个上游接口 fnOS 尚不存在，
//   SaveShareAsync / PurgeLegacyTempFoldersAsync 先以公开方法提供，
//   整合时协调者照上游在 GeZi.Core.Api 新增接口并让本类实现即可。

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

namespace GeZi.Providers.Pan115
{
    /// <summary>
    /// 115 网盘客户端：网页 Cookie 登录；分享走 share/snap 列目录、
    /// 转存（share/receive）优先取链、proapi app/share/downurl 免转存兜底；
    /// 自有盘走电脑端加密 downurl（app/chrome/downurl）。
    /// </summary>
    public sealed class Pan115Client : IPanProvider, IPanLoginStateSource
    {
        /// <summary>诊断日志钩子，由主程序挂到落盘日志（Detail 级）。只记操作与计数，绝不记 Cookie/提取码/直链。</summary>
        public static Action<string> Log;

        private static void Diag(string msg)
        {
            try
            {
                var h = Log;
                if (h != null) h(msg);
            }
            catch
            {
                // 日志失败勿影响取链
            }
        }

        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly Pan115Session _session;
        private readonly string _apiBase;
        private readonly string _shareSnapBase;
        private readonly string _proApiBase;
        private readonly Func<string, byte[], string> _responseDecoder;
        private string _nick = "";
        private string _avatarUrl = "";
        private string _lastError = "";
        private PanLoginState _loginState = PanLoginState.Unknown("尚未校验");
        private readonly Dictionary<string, string> _shareUserIds = new Dictionary<string, string>();
        private bool _disposed;

        public Pan115Client(string cookie)
            : this(cookie, null, null, null, null)
        {
        }

        /// <summary>
        /// 内部构造函数（mock 契约测试用）：可注入三个 API 基址指向本地
        /// MockHttpServer。responseDecoder 是取链响应解码接缝——115 的
        /// downurl 响应由服务端私钥签名、本地无法伪造（见 Pan115Crypto），
        /// 测试注入直通解码器后 mock 才能回明文 JSON；生产恒为 null，
        /// 走 Pan115Crypto.Decode。
        /// </summary>
        internal Pan115Client(string cookie, string apiBase, string shareSnapBase,
            string proApiBase, Func<string, byte[], string> responseDecoder)
        {
            _session = new Pan115Session(cookie ?? "");
            _apiBase = TrimBase(apiBase, Pan115Constants.ApiBase);
            _shareSnapBase = TrimBase(shareSnapBase, Pan115Constants.ShareSnapBase);
            _proApiBase = TrimBase(proApiBase, Pan115Constants.ProApiBase);
            _responseDecoder = responseDecoder ?? Pan115Crypto.Decode;
            _handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                MaxConnectionsPerServer = 16,
            };
            NetworkOptions.ApplyTo(_handler);
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        private static string TrimBase(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value.TrimEnd('/');
        }

        // 建议枚举：PanKind.Pan115 = 5（与上游 v2.5.0 一致，4 留给 C139）。
        public PanKind Kind { get { return PanKind.Pan115; } }
        public string DisplayName { get { return Pan115Constants.DisplayName; } }
        public PanCapabilities Capabilities { get { return Pan115Constants.Capabilities(); } }
        public bool IsLoggedIn { get { return _session.HasSession; } }
        public string AccountName { get { return string.IsNullOrEmpty(_nick) ? _session.UserId : _nick; } }
        public string AccountId { get { return _session.UserId; } }
        public string AvatarUrl { get { return _avatarUrl ?? ""; } }
        public string LastError { get { return _lastError; } }
        public PanLoginState LoginState { get { return _loginState; } }

        /// <summary>当前会话 Cookie 串（供 CredentialSnapshot 回写；只许进持久化，绝不进日志）。</summary>
        public string CookieStr
        {
            get { return _session.BuildCookieString(); }
        }

        /// <summary>会话 Cookie 被服务端 Set-Cookie 续期更新后触发，供上层回写持久化（与 UC 同名同义）。</summary>
        public event Action CredentialChanged;

        private void RaiseCredentialChanged()
        {
            try { CredentialChanged?.Invoke(); }
            catch { /* 订阅方落盘失败不能炸掉请求流程 */ }
        }

        private static long AsLongOr(object o, long fallback)
        {
            long v = PanJson.AsLong(o);
            return v != 0 ? v : fallback;
        }

        /// <summary>分享页 Referer：115 分享接口按分享页校验来源（与 115driver 一致）。含提取码，只进请求头不进日志。</summary>
        private static string ShareReferer(string shareCode, string passcode)
        {
            string code = shareCode ?? "";
            if (string.IsNullOrEmpty(passcode))
                return Pan115Constants.ShareHost + "/s/" + code;
            return Pan115Constants.ShareHost + "/s/" + code + "?password=" + passcode + "&";
        }

        private HttpRequestMessage BuildRequest(HttpMethod method, string url, string body = null,
            string ua = null, string referer = null)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("User-Agent", ua ?? Pan115Constants.WebUa);
            req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
            req.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
            req.Headers.TryAddWithoutValidation("Referer",
                string.IsNullOrEmpty(referer) ? Pan115Constants.Referer : referer);
            string cookie = _session.BuildCookieString();
            if (!string.IsNullOrEmpty(cookie))
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (body != null)
                req.Content = new StringContent(body, Encoding.UTF8,
                    "application/x-www-form-urlencoded");
            return req;
        }

        /// <summary>从响应头 Set-Cookie 里取 path 绑定的下载专用 Cookie（115 直链 CDN 只认这一条）。</summary>
        internal static string ExtractGuestCookie(IEnumerable<string> setCookieHeaders)
        {
            if (setCookieHeaders == null)
                return "";
            string fallback = null;
            foreach (var raw in setCookieHeaders)
            {
                string name, value, path;
                if (!Pan115Session.TryParseSetCookie(raw, out name, out value, out path))
                    continue;
                string pair = name + "=" + value;
                if (fallback == null)
                    fallback = pair;
                if (!string.IsNullOrEmpty(path) && path != "/")
                    return pair;
            }
            return fallback ?? "";
        }

        private sealed class RawResponse
        {
            public int Status;
            public string Text = "";
            public string GuestCookie = "";
        }

        /// <summary>
        /// 发请求并跟随重定向（115 proapi 取链有时先 302 到
        /// dl.115cdn.net/files/dl302?…，GET 该地址才返回 JSON；网页接口
        /// 登录失效时也可能 302 到登录页）。POST 重定向后改 GET（与上游一致）。
        /// 每一跳都做 Set-Cookie 续期合并。
        /// </summary>
        private async Task<RawResponse> SendFollowingRedirectsAsync(
            HttpMethod method, string url, string body, string ua, string referer,
            CancellationToken cancel)
        {
            string currentUrl = url;
            HttpMethod currentMethod = method;
            string currentBody = body;
            string guestCookie = "";
            for (int hop = 0; hop <= 4; hop++)
            {
                using (var req = BuildRequest(currentMethod, currentUrl, currentBody, ua, referer))
                using (var res = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                {
                    IEnumerable<string> setCookies;
                    if (res.Headers.TryGetValues("Set-Cookie", out setCookies))
                    {
                        var list = new List<string>(setCookies);
                        if (_session.MergeSetCookies(list))
                            RaiseCredentialChanged();
                        string guest = ExtractGuestCookie(list);
                        if (!string.IsNullOrEmpty(guest))
                            guestCookie = guest;
                    }

                    if (IsRedirect(res.StatusCode) && res.Headers.Location != null)
                    {
                        Uri next = res.Headers.Location.IsAbsoluteUri
                            ? res.Headers.Location
                            : new Uri(new Uri(currentUrl), res.Headers.Location);
                        if (next.AbsolutePath.IndexOf("login", StringComparison.OrdinalIgnoreCase) >= 0
                            || next.Host.IndexOf("passport", StringComparison.OrdinalIgnoreCase) >= 0)
                            throw new QuarkApiException(
                                "115 登录已失效，请重新网页登录后粘贴 Cookie", "990001", null, 401);
                        if (hop == 4)
                            break;
                        currentUrl = next.ToString();
                        currentMethod = HttpMethod.Get;
                        currentBody = null;
                        continue;
                    }

                    string text = res.Content == null
                        ? ""
                        : await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    return new RawResponse
                    {
                        Status = (int)res.StatusCode,
                        Text = text ?? "",
                        GuestCookie = guestCookie,
                    };
                }
            }
            throw new QuarkApiException("115 请求被重定向但未返回结果，请稍后重试", "Redirect");
        }

        private static bool IsRedirect(HttpStatusCode code)
        {
            int c = (int)code;
            return c == 301 || c == 302 || c == 303 || c == 307 || c == 308;
        }

        /// <summary>
        /// 把原始响应解析成 JSON 并做业务状态检查。
        /// 非 JSON（验证页/风控页）带 HTTP 状态码报错，与 0.0.10
        /// 「非 JSON 分享响应保留 HTTP 状态」口径一致；
        /// PanJson.Deserialize 解析失败返回 null（不抛），这里据此判定。
        /// </summary>
        internal static object ParseJsonResponse(string text, int httpStatus)
        {
            if (httpStatus == 401)
                throw new QuarkApiException(
                    "115 登录已失效，请重新网页登录后粘贴 Cookie", "401", null, 401);
            if (httpStatus < 200 || httpStatus >= 300)
                throw new QuarkApiException(
                    "115 请求失败（HTTP " + httpStatus + "），请稍后重试",
                    httpStatus.ToString(), null, httpStatus);
            object json = PanJson.Deserialize(text);
            if (json == null || PanJson.AsDict(json) == null)
                throw new QuarkApiException(
                    "115 返回了非 JSON 内容（HTTP " + httpStatus
                    + "），可能触发了验证页面，请在 115 网页完成验证后重试",
                    "Verify", null, httpStatus);
            return CheckState(json);
        }

        private async Task<object> GetJsonAsync(string url, CancellationToken cancel,
            string ua = null, string referer = null)
        {
            var raw = await SendFollowingRedirectsAsync(
                HttpMethod.Get, url, null, ua, referer, cancel).ConfigureAwait(false);
            return ParseJsonResponse(raw.Text, raw.Status);
        }

        private async Task<(object json, string guestCookie)> PostFormAsync(
            string url, string form, CancellationToken cancel,
            string ua = null, string referer = null)
        {
            var raw = await SendFollowingRedirectsAsync(
                HttpMethod.Post, url, form, ua, referer, cancel).ConfigureAwait(false);
            return (ParseJsonResponse(raw.Text, raw.Status), raw.GuestCookie);
        }

        /// <summary>
        /// 业务状态检查：把 115 的 errno/state 翻译成中文异常。
        /// 错误码约定（上层/探测据此分级）：990001 登录失效、4100008 提取码、
        /// 4100002 分享失效、NoSpace 容量不足、Risk 风控、Verify 验证页。
        /// </summary>
        internal static object CheckState(object json)
        {
            long errno = PanJson.AsLong(PanJson.Get(json, "errno"));
            if (errno == 0) errno = PanJson.AsLong(PanJson.Get(json, "errNo"));
            if (errno == 0) errno = PanJson.AsLong(PanJson.Get(json, "code"));
            string msg = PanJson.AsString(PanJson.Get(json, "error"))
                ?? PanJson.AsString(PanJson.Get(json, "errmsg"))
                ?? PanJson.AsString(PanJson.Get(json, "message"))
                ?? PanJson.AsString(PanJson.Get(json, "msg")) ?? "";
            object stateObj = PanJson.Get(json, "state");
            bool state = PanJson.AsBool(stateObj);
            // 个别接口不带 state 字段、只带 errno=0 + data，按成功处理；
            // 带 state=false 的仍按上游口径走下面的错误翻译。
            if (stateObj == null && errno == 0)
                return json;
            if (state && errno == 0)
                return json;

            if (errno == 99 || errno == 401 || errno == 990001)
                throw new QuarkApiException(
                    "115 登录已失效，请重新网页登录后粘贴 Cookie", "990001");
            if (errno == 4100001 || msg.IndexOf("同意分享协议", StringComparison.Ordinal) >= 0)
                throw new QuarkApiException(
                    "请先在 115 官网同意分享协议，再返回创建分享", "4100001");
            if (msg.IndexOf("提取码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("访问码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("密码", StringComparison.Ordinal) >= 0
                || msg.IndexOf("口令", StringComparison.Ordinal) >= 0)
                throw new PasscodeRequiredException(
                    "115 提取码错误或缺失，请检查后重试（" + msg + "）", null, "4100008");
            if (msg.IndexOf("取消", StringComparison.Ordinal) >= 0
                || msg.IndexOf("过期", StringComparison.Ordinal) >= 0
                || msg.IndexOf("不存在", StringComparison.Ordinal) >= 0)
                throw new QuarkApiException(
                    "115 文件或分享已失效，请刷新或重新获取分享链接", "4100002");
            if (msg.IndexOf("空间不足", StringComparison.Ordinal) >= 0
                || msg.IndexOf("容量不足", StringComparison.Ordinal) >= 0
                || msg.IndexOf("存储空间", StringComparison.Ordinal) >= 0)
                throw new QuarkApiException(
                    "115 网盘空间不足，无法转存（" + msg + "）", "NoSpace");
            if (errno == 50029 || msg.IndexOf("版本过低", StringComparison.Ordinal) >= 0)
                throw new QuarkApiException(
                    "115 接口拒绝了当前客户端版本（" + errno + "），请稍后重试或更新程序",
                    errno.ToString());
            if (msg.IndexOf("频繁", StringComparison.Ordinal) >= 0
                || msg.IndexOf("验证", StringComparison.Ordinal) >= 0
                || msg.IndexOf("风控", StringComparison.Ordinal) >= 0)
                throw new QuarkApiException(
                    "115 请求受限，请稍后重试或在官方网页完成验证", "Risk");
            if (!state && (msg.IndexOf("未登录", StringComparison.Ordinal) >= 0
                || msg.IndexOf("请登录", StringComparison.Ordinal) >= 0
                || msg.IndexOf("登录已失效", StringComparison.Ordinal) >= 0
                || msg.IndexOf("登录失效", StringComparison.Ordinal) >= 0))
                throw new QuarkApiException(
                    "115 登录已失效，请重新网页登录后粘贴 Cookie", "990001");
            throw new QuarkApiException(
                "115 请求未成功（" + errno + "）：" + msg, errno.ToString());
        }

        private void RequireLogin(string operation)
        {
            if (!IsLoggedIn)
                throw new QuarkApiException(
                    "115网盘未登录：" + operation + "需要登录态。"
                    + "请先在「登录」页粘贴 115 网页登录 Cookie 后再试。", "990001");
        }

        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
            {
                _loginState = PanLoginState.Expired("没有 UID Cookie");
                _lastError = _loginState.Reason;
                return (false, "");
            }
            try
            {
                object res = await GetJsonAsync(_apiBase + "/user/info?ct=json", cancel)
                    .ConfigureAwait(false);
                ParseUserInfo(res);
                string nick = string.IsNullOrEmpty(_nick) ? _session.UserId : _nick;
                _loginState = PanLoginState.Ok(nick);
                _lastError = "";
                return (true, nick);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _loginState = Pan115LoginClassifier.FromException(ex);
                _lastError = _loginState.Reason;
                return (false, "");
            }
        }

        /// <summary>
        /// 解析 /user/info 响应。上游形态 data 是昵称字符串；
        /// 这里同时兼容 data 为对象（user_name/nick_name/user_id/face 等），
        /// 拿不到昵称时回落 UID，绝不因字段形态差异误判登录失效。
        /// </summary>
        internal void ParseUserInfo(object res)
        {
            object data = PanJson.Get(res, "data");
            string nick = data as string;
            if (nick == null && data != null)
            {
                nick = PanJson.AsString(PanJson.Get(data, "user_name"))
                    ?? PanJson.AsString(PanJson.Get(data, "nick_name"))
                    ?? PanJson.AsString(PanJson.Get(data, "nickname"))
                    ?? PanJson.AsString(PanJson.Get(data, "name"));
                string face = PanJson.AsString(PanJson.Get(data, "face"))
                    ?? PanJson.AsString(PanJson.Get(data, "avatar"))
                    ?? PanJson.AsString(PanJson.Get(data, "user_face"));
                if (!string.IsNullOrEmpty(face))
                    _avatarUrl = face;
            }
            if (!string.IsNullOrEmpty(nick))
                _nick = nick;
        }

        /// <summary>
        /// 列分享目录（share/snap，含提取码）。parentFid 传 "0"/空为分享根，
        /// 传子目录 cid 递归展开（ShareTreeExpander 所需接口）。
        /// 上游只取第一页 100 条；这里分页取全（上限 100 页），
        /// 否则大目录递归展开会静默丢文件。
        /// </summary>
        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new QuarkApiException("分享引用为空。");
            string cid = string.IsNullOrEmpty(parentFid) ? "0" : parentFid;
            var list = new List<PanFileEntry>();
            int offset = 0;
            for (int page = 0; page < 100; page++)
            {
                string url = _shareSnapBase + "/share/snap?share_code="
                    + Uri.EscapeDataString(shareRef.ShareId ?? "")
                    + "&receive_code=" + Uri.EscapeDataString(shareRef.Passcode ?? "")
                    + "&offset=" + offset + "&limit=100&asc=0&cid="
                    + Uri.EscapeDataString(cid) + "&format=json";
                object res = await GetJsonAsync(url, cancel, null,
                    ShareReferer(shareRef.ShareId, shareRef.Passcode)).ConfigureAwait(false);
                object data = PanJson.Get(res, "data");
                string uid = PanJson.AsString(PanJson.GetPath(data, "userinfo", "user_id")) ?? "";
                if (!string.IsNullOrEmpty(uid) && !string.IsNullOrEmpty(shareRef.ShareId))
                    _shareUserIds[shareRef.ShareId] = uid;
                var arr = PanJson.AsArray(PanJson.Get(data, "list"));
                if (arr == null || arr.Length == 0)
                    break;
                foreach (var it in arr)
                {
                    var entry = ParseShareEntry(it);
                    if (entry != null)
                        list.Add(entry);
                }
                long count = PanJson.AsLong(PanJson.Get(data, "count"));
                offset += arr.Length;
                if (arr.Length < 100 || (count > 0 && offset >= count))
                    break;
            }
            Diag("pan115 list_share entries=" + list.Count);
            return list;
        }

        /// <summary>share/snap 条目映射：fc=0 是目录（id 取 cid），否则文件（id 取 fid）；pc 是 pickcode。</summary>
        internal static PanFileEntry ParseShareEntry(object it)
        {
            string fid = PanJson.AsString(PanJson.Get(it, "fid")) ?? "";
            bool isDir = AsLongOr(PanJson.Get(it, "fc"), fid.Length == 0 ? 0 : 1) == 0;
            string id = isDir ? (PanJson.AsString(PanJson.Get(it, "cid")) ?? "") : fid;
            if (string.IsNullOrEmpty(id))
                return null;
            return new PanFileEntry
            {
                Fid = id,
                Name = PanJson.AsString(PanJson.Get(it, "n")) ?? "",
                Size = isDir ? 0 : PanJson.AsLong(PanJson.Get(it, "s")),
                IsDir = isDir,
                Token = PanJson.AsString(PanJson.Get(it, "pc")) ?? "",
                Sha1 = PanJson.AsString(PanJson.Get(it, "sha1")),
            };
        }

        /// <summary>
        /// 分享取直链：转存优先（与上游默认路线一致——自有盘直链更稳），
        /// 转存失败（容量不足等）降级免转存直链（与 fnOS 阿里口径一致）。
        /// 提取码错 / 登录失效是两条路线共同的确定性失败，不做无谓兜底，
        /// 直接把明确原因抛给上层。
        /// </summary>
        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new QuarkApiException("分享引用为空。");
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();
            try
            {
                return await SaveShareAsync(shareRef, files, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (PasscodeRequiredException)
            {
                throw;
            }
            catch (QuarkApiException ex) when (IsLoginExpired(ex))
            {
                throw;
            }
            catch (Exception saveEx)
            {
                Diag("pan115 save_share failed, fallback transfer-free: "
                    + saveEx.GetType().Name);
                try
                {
                    return await GetShareDownloadLinksTransferFreeAsync(shareRef, files, cancel)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception freeEx)
                {
                    throw new QuarkApiException(
                        "115 转存取链失败：" + saveEx.Message
                        + "；免转存也失败：" + freeEx.Message,
                        (freeEx as QuarkApiException)?.Code);
                }
            }
        }

        private static bool IsLoginExpired(QuarkApiException ex)
        {
            string code = ex?.Code?.ToString() ?? "";
            return code == "990001" || code == "401"
                || (ex != null && ex.HttpStatus == 401);
        }

        /// <summary>
        /// 免转存取直链：proapi app/share/downurl（m115 加密，与 115driver 一致；
        /// 旧接口 webapi.115.com/share/downurl 对第三方客户端一律
        /// 50029「当前版本过低」，上游 2026-09 起已弃用）。
        /// </summary>
        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksTransferFreeAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            var result = new List<DownloadLink>();
            if (files == null || files.Count == 0)
                return result;
            string shareCode = shareRef?.ShareId ?? "";
            string receiveCode = shareRef?.Passcode ?? "";
            string referer = ShareReferer(shareCode, receiveCode);
            foreach (var f in files)
            {
                if (f == null || f.IsDir)
                    continue;
                var key = Pan115Crypto.NewKey();
                string payload = "{\"share_code\":\"" + Escape(shareCode)
                    + "\",\"receive_code\":\"" + Escape(receiveCode)
                    + "\",\"file_id\":\"" + Escape(f.Fid ?? "") + "\"}";
                string data = Pan115Crypto.Encode(payload, key);
                var post = await PostFormAsync(
                    _proApiBase + "/app/share/downurl?t=" + UnixNow(),
                    "data=" + Uri.EscapeDataString(data), cancel,
                    Pan115Constants.ClientUa, referer).ConfigureAwait(false);
                string enc = PanJson.AsString(PanJson.Get(post.json, "data")) ?? "";
                if (string.IsNullOrEmpty(enc))
                    throw new QuarkApiException(
                        "115 未返回可用下载地址，请检查官方网页中的下载权限", "NoUrl");
                string plain = DecodeDownUrlResponse(enc, key);
                result.Add(ParseShareDownUrlResponse(plain, f, post.guestCookie));
            }
            return result;
        }

        private string DecodeDownUrlResponse(string enc, byte[] key)
        {
            try
            {
                return _responseDecoder(enc, key);
            }
            catch (Exception ex) when (!(ex is QuarkApiException))
            {
                // 解密失败只报类型，不带密文/明文片段（可能含直链签名）
                throw new QuarkApiException(
                    "115 下载响应解密失败（" + ex.GetType().Name + "），请稍后重试", "Decode");
            }
        }

        /// <summary>解析 app/share/downurl 解密后的 JSON：{fn, fs, sha1, url:{url}}。</summary>
        internal static DownloadLink ParseShareDownUrlResponse(
            string plain, PanFileEntry f, string guestCookie)
        {
            object decoded = PanJson.Deserialize(plain);
            string fileUrl = PanJson.AsString(PanJson.GetPath(decoded, "url", "url"))
                ?? PanJson.AsString(PanJson.Get(decoded, "url")) ?? "";
            if (string.IsNullOrEmpty(fileUrl))
                throw new QuarkApiException(
                    "115 未返回可用下载地址，请检查官方网页中的下载权限", "NoUrl");
            long size = AsLongOr(PanJson.Get(decoded, "fs"), f?.Size ?? 0);
            return new DownloadLink
            {
                Fid = f?.Fid,
                Name = PanJson.AsString(PanJson.Get(decoded, "fn")) ?? f?.Name,
                Size = size > 0 ? size : (f?.Size ?? 0),
                Sha1 = PanJson.AsString(PanJson.Get(decoded, "sha1")) ?? f?.Sha1,
                DownloadUrl = fileUrl,
                GuestCookie = guestCookie,
                MaxConnections = ParseConnLimit(fileUrl),
            };
        }

        private static string Escape(string s)
        {
            return (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static long UnixNow()
        {
            return (long)(DateTime.UtcNow
                - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        /// <summary>115 直链 URL 的 c 参数是同时连接数上限（0=不限），超过会 403「115 pmt 3-2」。</summary>
        internal static int ParseConnLimit(string url)
        {
            if (string.IsNullOrEmpty(url))
                return 0;
            int q = url.IndexOf('?');
            if (q < 0)
                return 0;
            string query = url.Substring(q + 1);
            int hash = query.IndexOf('#');
            if (hash >= 0)
                query = query.Substring(0, hash);
            foreach (var part in query.Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0)
                    continue;
                if (!string.Equals(part.Substring(0, eq), "c", StringComparison.Ordinal))
                    continue;
                int v;
                if (int.TryParse(part.Substring(eq + 1), out v) && v > 0)
                    return v;
            }
            return 0;
        }

        /// <summary>自有盘取直链：app/chrome/downurl（pickcode + m115 加密）。</summary>
        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            var result = new List<DownloadLink>();
            if (files == null || files.Count == 0)
                return result;
            foreach (var f in files)
            {
                if (f == null || f.IsDir)
                    continue;
                string pick = f.Token ?? "";
                if (string.IsNullOrEmpty(pick))
                    throw new QuarkApiException("115 下载标识缺失，请刷新文件列表", "NoPick");
                var key = Pan115Crypto.NewKey();
                string payload = "{\"pickcode\":\"" + Escape(pick) + "\"}";
                string data = Pan115Crypto.Encode(payload, key);
                var post = await PostFormAsync(
                    _proApiBase + "/app/chrome/downurl?t=" + UnixNow(),
                    "data=" + Uri.EscapeDataString(data), cancel,
                    Pan115Constants.ClientUa).ConfigureAwait(false);
                string enc = PanJson.AsString(PanJson.Get(post.json, "data")) ?? "";
                if (string.IsNullOrEmpty(enc))
                    throw new QuarkApiException("115 未返回下载信息", "NoData");
                string plain = DecodeDownUrlResponse(enc, key);
                result.Add(ParseOwnDownUrlResponse(plain, f, post.guestCookie));
            }
            return result;
        }

        /// <summary>
        /// 解析 app/chrome/downurl 解密后的 JSON：
        /// 形如 { "&lt;fid&gt;": { file_name, file_size, sha1, url: { url } } }，
        /// 按 115driver 取第一个带 url 的项。
        /// </summary>
        internal static DownloadLink ParseOwnDownUrlResponse(
            string plain, PanFileEntry f, string guestCookie)
        {
            object decoded = PanJson.Deserialize(plain);
            object info = null;
            var dict = PanJson.AsDict(decoded);
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    if (kv.Value != null && PanJson.Get(kv.Value, "url") != null)
                    {
                        info = kv.Value;
                        break;
                    }
                }
            }
            if (info == null)
                info = decoded;
            string url = PanJson.AsString(PanJson.GetPath(info, "url", "url"));
            if (string.IsNullOrEmpty(url))
            {
                object u = PanJson.Get(info, "url");
                url = u is string ? (string)u : (PanJson.AsString(PanJson.Get(u, "url")) ?? "");
            }
            if (string.IsNullOrEmpty(url))
                throw new QuarkApiException(
                    "115 未返回可用下载地址，请检查官方网页中的下载权限", "NoUrl");
            long size = AsLongOr(PanJson.Get(info, "file_size"), f?.Size ?? 0);
            return new DownloadLink
            {
                Fid = f?.Fid,
                Name = PanJson.AsString(PanJson.Get(info, "file_name")) ?? f?.Name,
                Size = size > 0 ? size : (f?.Size ?? 0),
                Sha1 = PanJson.AsString(PanJson.Get(info, "sha1")) ?? f?.Sha1,
                DownloadUrl = url,
                GuestCookie = guestCookie,
                MaxConnections = ParseConnLimit(url),
            };
        }

        /// <summary>
        /// 清理转存临时目录（DownloadLink.StoredId）。失败只记 LastError 不抛：
        /// 清理是收尾动作，抛异常会盖住下载本身的结果（接口约定）。
        /// 同一批次多条链共享同一临时目录 id，这里去重后只删一次。
        /// </summary>
        public async Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            if (storedIds == null || storedIds.Count == 0)
                return;
            var unique = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in storedIds)
                if (!string.IsNullOrEmpty(id) && seen.Add(id))
                    unique.Add(id);
            if (unique.Count == 0)
                return;
            try
            {
                await DeleteFilesAsync(unique, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastError = "115 临时转存清理失败：" + ex.Message;
                Diag("pan115 cleanup_stored failed: " + ex.GetType().Name);
            }
        }

        private async Task<string> CreateFolderAsync(string pid, string name, CancellationToken cancel)
        {
            string form = "pid=" + Uri.EscapeDataString(string.IsNullOrEmpty(pid) ? "0" : pid)
                + "&cname=" + Uri.EscapeDataString(name ?? "");
            var post = await PostFormAsync(_apiBase + "/files/add", form, cancel)
                .ConfigureAwait(false);
            string cid = PanJson.AsString(PanJson.Get(post.json, "cid"))
                ?? PanJson.AsString(PanJson.GetPath(post.json, "data", "cid")) ?? "";
            if (string.IsNullOrEmpty(cid))
                throw new QuarkApiException("115 创建临时文件夹失败", "empty");
            return cid;
        }

        /// <summary>根目录 GeZi 中转文件夹：已有就复用，没有就建（与阿里/上游各家一致）。</summary>
        private async Task<string> EnsureRootFolderAsync(CancellationToken cancel)
        {
            try
            {
                var root = await ListOwnDirAsync("0", cancel).ConfigureAwait(false);
                foreach (var e in root)
                {
                    if (e.IsDir && string.Equals(e.Name, "GeZi", StringComparison.Ordinal))
                        return e.Fid;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 列根目录失败不阻断转存：下面仍会尝试建 GeZi。
            }
            return await CreateFolderAsync("0", "GeZi", cancel).ConfigureAwait(false);
        }

        /// <summary>
        /// 清理旧版留在根目录的 GeZi临时转存_* 文件夹
        /// （只处理本程序生成的旧命名，不碰用户目录；上游 IPanLegacyTempCleaner）。
        /// </summary>
        public async Task<int> PurgeLegacyTempFoldersAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
                return 0;
            IReadOnlyList<QuarkFileEntry> root;
            try { root = await ListOwnDirAsync("0", cancel).ConfigureAwait(false); }
            catch (QuarkApiException) { return 0; }
            var ids = new List<string>();
            foreach (QuarkFileEntry e in root)
            {
                if (e.IsDir && !string.IsNullOrEmpty(e.Name)
                    && e.Name.StartsWith("GeZi临时转存_", StringComparison.Ordinal))
                    ids.Add(e.Fid);
            }
            if (ids.Count == 0)
                return 0;
            await DeleteFilesAsync(ids, cancel).ConfigureAwait(false);
            return ids.Count;
        }

        /// <summary>
        /// 转存分享到自己的临时文件夹再取链（上游 IPanShareSaver 默认路线）：
        /// 根目录 GeZi 下建 t_&lt;12位&gt; 随机子目录，share/receive 转存，
        /// 列临时目录按「名字+大小」对账（同名文件不串），再走自有盘取链。
        /// 返回链的 StoredId 是临时目录 id，下载结束后由上层 CleanupStoredAsync 删除；
        /// 失败时当场删临时目录，不留垃圾。
        /// </summary>
        public async Task<IReadOnlyList<DownloadLink>> SaveShareAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            RequireLogin("转存分享");
            var result = new List<DownloadLink>();
            if (files == null || files.Count == 0)
                return result;
            string shareCode = shareRef?.ShareId ?? "";
            string receiveCode = shareRef?.Passcode ?? "";
            var targets = new List<PanFileEntry>();
            var ids = new List<string>();
            foreach (var f in files)
            {
                if (f != null && !f.IsDir && !string.IsNullOrEmpty(f.Fid))
                {
                    targets.Add(f);
                    ids.Add(f.Fid);
                }
            }
            if (ids.Count == 0)
                return result;

            string rootId = await EnsureRootFolderAsync(cancel).ConfigureAwait(false);
            if (string.IsNullOrEmpty(rootId))
                throw new QuarkApiException("115 无法创建 GeZi 中转文件夹", "empty");
            string tempName = "t_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string tempId = await CreateFolderAsync(rootId, tempName, cancel).ConfigureAwait(false);
            try
            {
                string form = "share_code=" + Uri.EscapeDataString(shareCode)
                    + "&receive_code=" + Uri.EscapeDataString(receiveCode)
                    + "&file_id=" + Uri.EscapeDataString(string.Join(",", ids))
                    + "&cid=" + Uri.EscapeDataString(tempId);
                await PostFormAsync(_apiBase + "/share/receive", form, cancel,
                    null, ShareReferer(shareCode, receiveCode)).ConfigureAwait(false);

                // 转存不返回新文件 id：列临时目录对账（重试等落盘）。
                var saved = new List<QuarkFileEntry>();
                for (int round = 0; round < 10; round++)
                {
                    if (round > 0)
                        await Task.Delay(500, cancel).ConfigureAwait(false);
                    saved.Clear();
                    var entries = await ListOwnDirAsync(tempId, cancel).ConfigureAwait(false);
                    foreach (var e in entries)
                        if (!e.IsDir)
                            saved.Add(e);
                    if (MatchSaved(targets, saved) != null)
                        break;
                }
                var matched = MatchSaved(targets, saved);
                if (matched == null)
                {
                    foreach (var f in targets)
                    {
                        bool found = false;
                        foreach (var e in saved)
                            if (string.Equals(e.Name ?? "", f.Name ?? "", StringComparison.Ordinal))
                                found = true;
                        if (!found)
                            throw new QuarkApiException(
                                "115 转存未确认文件「" + f.Name + "」", "partial");
                    }
                    throw new QuarkApiException("115 转存未确认全部文件", "partial");
                }

                var ownTargets = new List<PanFileEntry>();
                var bySavedFid = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < targets.Count; i++)
                {
                    var e = matched[i];
                    ownTargets.Add(new PanFileEntry
                    {
                        Fid = e.Fid,
                        Token = e.Token,
                        Name = e.Name,
                        Size = e.Size > 0 ? e.Size : targets[i].Size,
                        Sha1 = targets[i].Sha1,
                    });
                    bySavedFid[e.Fid] = targets[i].Fid;
                }
                var links = await GetOwnDownloadLinksAsync(ownTargets, cancel).ConfigureAwait(false);
                foreach (var l in links)
                {
                    string origFid;
                    if (bySavedFid.TryGetValue(l.Fid ?? "", out origFid))
                    {
                        l.StoredFileId = l.Fid;
                        l.Fid = origFid;
                    }
                    l.StoredId = tempId;
                    result.Add(l);
                }
                Diag("pan115 save_share links=" + result.Count);
                return result;
            }
            catch
            {
                try
                {
                    await DeleteFilesAsync(new List<string> { tempId },
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch { /* 转存失败时清理临时目录；清理失败不盖住原始错误。 */ }
                throw;
            }
        }

        /// <summary>
        /// 转存对账：每个目标文件匹配一个未用过的同名副本（大小已知时优先同大小），
        /// 全部匹配上才返回与 targets 等长的列表，否则返回 null。
        /// </summary>
        internal static List<QuarkFileEntry> MatchSaved(
            IList<PanFileEntry> targets, IList<QuarkFileEntry> saved)
        {
            var used = new bool[saved.Count];
            var matched = new List<QuarkFileEntry>();
            foreach (var f in targets)
            {
                int pick = -1;
                for (int i = 0; i < saved.Count; i++)
                {
                    if (used[i])
                        continue;
                    if (!string.Equals(saved[i].Name ?? "", f.Name ?? "", StringComparison.Ordinal))
                        continue;
                    if (f.Size > 0 && saved[i].Size > 0 && saved[i].Size != f.Size)
                    {
                        if (pick < 0)
                            pick = i; // 同名不同大小先记下，找不到同大小再用
                        continue;
                    }
                    pick = i;
                    break;
                }
                if (pick < 0)
                    return null;
                used[pick] = true;
                matched.Add(saved[pick]);
            }
            return matched;
        }

        /// <summary>删除自己网盘的文件/目录（进回收站，rb/delete）。失败抛异常（用户主动删除语义）。</summary>
        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            if (fileIds == null || fileIds.Count == 0)
                return;
            var sb = new StringBuilder();
            sb.Append("pid=0&ignore_warn=1");
            for (int i = 0; i < fileIds.Count; i++)
                sb.Append("&fid[").Append(i).Append("]=")
                  .Append(Uri.EscapeDataString(fileIds[i] ?? ""));
            string form = sb.ToString();
            try
            {
                await PostFormAsync(_apiBase + "/rb/delete", form, cancel).ConfigureAwait(false);
            }
            catch (QuarkApiException ex)
                when (string.Equals(ex.Code as string, "800007", StringComparison.Ordinal))
            {
                // 115 删除文件夹可能返回 800007（需确认），按参考项目再确认一次。
                await PostFormAsync(_apiBase + "/rb/delete", form, cancel).ConfigureAwait(false);
            }
        }

        /// <summary>列自己网盘目录（files，分页取全；parentId 空/"0" 为根目录）。</summary>
        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            string cid = string.IsNullOrEmpty(parentId) ? "0" : parentId;
            var list = new List<QuarkFileEntry>();
            int offset = 0;
            for (int page = 0; page < 100; page++)
            {
                string url = _apiBase + "/files?aid=1&cid=" + Uri.EscapeDataString(cid)
                    + "&o=user_ptime&asc=0&offset=" + offset + "&show_dir=1&limit=100"
                    + "&snap=0&natsort=1&record_open_time=1&count_folders=1&format=json";
                object res = await GetJsonAsync(url, cancel).ConfigureAwait(false);
                var arr = PanJson.AsArray(PanJson.Get(res, "data"));
                if (arr == null || arr.Length == 0)
                    break;
                foreach (var it in arr)
                {
                    var entry = ParseOwnEntry(it);
                    if (entry != null)
                        list.Add(entry);
                }
                long count = PanJson.AsLong(PanJson.Get(res, "count"));
                offset += arr.Length;
                if (arr.Length < 100 || (count > 0 && offset >= count))
                    break;
            }
            return list;
        }

        /// <summary>自有盘条目映射：无 fid 的是目录（id 取 cid）；pc 是 pickcode（取链必需）。</summary>
        internal static QuarkFileEntry ParseOwnEntry(object it)
        {
            string fid = PanJson.AsString(PanJson.Get(it, "fid")) ?? "";
            bool isDir = string.IsNullOrEmpty(fid);
            string id = isDir ? (PanJson.AsString(PanJson.Get(it, "cid")) ?? "") : fid;
            if (string.IsNullOrEmpty(id))
                return null;
            return new QuarkFileEntry
            {
                Fid = id,
                Name = PanJson.AsString(PanJson.Get(it, "n")) ?? "",
                Size = isDir ? 0 : PanJson.AsLong(PanJson.Get(it, "s")),
                IsDir = isDir,
                Token = PanJson.AsString(PanJson.Get(it, "pc")) ?? "",
            };
        }

        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            object res = await GetJsonAsync(
                _apiBase + "/files/index_info?count_space_nums=1", cancel).ConfigureAwait(false);
            object space = PanJson.GetPath(res, "data", "space_info");
            return new PanSpaceInfo
            {
                Total = PanJson.AsLong(PanJson.GetPath(space, "all_total", "size")),
                Used = PanJson.AsLong(PanJson.GetPath(space, "all_use", "size")),
            };
        }

        /// <summary>
        /// 轻量探测分享有效性：只打 share/snap limit=1。
        /// 提取码错/分享失效判 Invalid；登录失效、风控、网络故障判 Unknown
        /// （绝不把「连不上/没登录」当成「链接已失效」，接口三态约定）。
        /// </summary>
        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            try
            {
                string url = _shareSnapBase + "/share/snap?share_code="
                    + Uri.EscapeDataString(shareRef?.ShareId ?? "")
                    + "&receive_code=" + Uri.EscapeDataString(shareRef?.Passcode ?? "")
                    + "&offset=0&limit=1&asc=0&cid=0&format=json";
                await GetJsonAsync(url, cancel, null,
                    ShareReferer(shareRef?.ShareId, shareRef?.Passcode)).ConfigureAwait(false);
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (QuarkApiException ex)
            {
                string code = ex.Code?.ToString() ?? "";
                if (code == "4100008" || code == "4100002" || code == "4100012")
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Invalid,
                        Reason = ex.Message,
                    };
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = ex.Message,
                };
            }
            catch (Exception ex)
            {
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = "115 探测失败（" + ex.GetType().Name + "），网络可能不通",
                };
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _http.Dispose(); } catch { }
            try { _handler.Dispose(); } catch { }
        }
    }
}
