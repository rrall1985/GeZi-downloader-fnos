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
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers.Shared;

namespace GeZi.Providers.Tianyi
{
    /// <summary>
    /// 天翼云盘客户端（主站 cloud.189.cn/api 通道，网页 Cookie 登录）。
    /// 移植自上游 v2.5.0 <c>TianyiClient</c>，按 fnOS 现有四家的口径适配：
    /// <list type="bullet">
    /// <item><c>apiBase</c> 可注入本地 mock（同 UC/阿里/迅雷），离线契约自测不需要账号。</item>
    /// <item>凭据续期走实例事件 <see cref="CredentialChanged"/> + <see cref="CookieStr"/>
    /// 快照（同 UC/阿里/迅雷），不用上游的静态回调 —— 静态回调在多账号下会串号。</item>
    /// <item>非 JSON 响应按夸克 <c>ParseApiResponse</c> 口径抛带 HTTP 状态码的中文异常，
    /// 响应体片段不进文案（可能含直链/令牌）。</item>
    /// <item>登录分类用 <see cref="TianyiLoginClassifier"/>（上游在共享
    /// <c>PanLoginClassifier</c> 里，fnOS 共享文件由协调者整合时可再并入）。</item>
    /// <item>上游的 <c>IPanShareSaver</c>/<c>IPanLegacyTempCleaner</c> 接口 fnOS Core
    /// 尚不存在，这里保留同名公开方法 <see cref="SaveShareAsync"/> /
    /// <see cref="PurgeLegacyTempFoldersAsync"/>，协调者补接口时直接挂上。</item>
    /// </list>
    /// <para>
    /// <b>取链路线：</b>天翼分享没有免转存直链（上游能力声明 TransferFree=false），
    /// 必须先转存到自己网盘的临时目录（<c>GeZi/t_&lt;随机&gt;</c>）再取个人直链；
    /// 临时目录 id 记在 <see cref="DownloadLink.StoredId"/>，由上层在下载终态后
    /// 调 <see cref="CleanupStoredAsync"/> 清理（取完链立刻删会让 CDN 回源失败）。
    /// </para>
    /// <para>
    /// <b>登录：</b>上游是内嵌网页登录抓 Cookie，fnOS 无内嵌窗口，
    /// 等价路线是粘贴 Cookie 自动识别（<see cref="TianyiLoginPaste"/>）。
    /// 天翼登录态绑定登录出口 IP，Cookie 需在与 fnOS 相同出口的网络下取得；
    /// 直连时本客户端强制 IPv4（对齐上游「登录禁 IPv6 + API 走 IPv4」），
    /// 走代理时出口由代理决定，不强制。
    /// </para>
    /// </summary>
    public sealed class TianyiClient : IPanProvider, IPanLoginStateSource
    {
        private readonly HttpClient _http;
        private readonly SocketsHttpHandler _handler;
        private readonly string _apiBase;
        private readonly int _pollDelayMs;
        private readonly object _cookieLock = new object();
        private string _cookie;
        private readonly Dictionary<string, string> _shareCookies =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private string _lastError = "";
        private PanLoginState _loginState = PanLoginState.Unknown("尚未校验");
        private string _nick = "";
        private string _userId = "";
        private bool _disposed;

        /// <param name="cookie">登录 Cookie（需含 COOKIE_LOGIN_USER 或 LOGIN_USER）。</param>
        /// <param name="apiBase">
        /// API 根地址。默认用真实端点；传别的值可以让客户端指向本地 mock 服务器，
        /// 从而在**不需要账号**的情况下验证请求构造是否正确（同 UC/阿里/迅雷）。
        /// </param>
        public TianyiClient(string cookie = null, string apiBase = null)
            : this(cookie, apiBase, 800)
        {
        }

        internal TianyiClient(string cookie, string apiBase, int pollDelayMs)
        {
            _cookie = cookie ?? "";
            _apiBase = string.IsNullOrEmpty(apiBase)
                ? TianyiConstants.ApiBase
                : apiBase.TrimEnd('/');
            _pollDelayMs = pollDelayMs < 0 ? 0 : pollDelayMs;
            _handler = new SocketsHttpHandler
            {
                UseCookies = false,
                AllowAutoRedirect = false,   // 3xx = 会话过期，不能跟跳（上游实测）
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                MaxConnectionsPerServer = 16,
            };
            NetworkOptions.ApplyTo(_handler);
            // 天翼 COOKIE_LOGIN_USER 绑定登录出口 IP：上游登录窗口禁 IPv6、
            // API 强制 IPv4 保证出口一致，否则 check ip error。
            // fnOS 直连时同样强制 IPv4；走代理时出口由代理决定，强制 IPv4
            // 只会把代理连接也绑死，故不适用。mock（非默认端点）不强制。
            if (string.IsNullOrEmpty(apiBase) && _handler.Proxy == null && !_handler.UseProxy)
                _handler.ConnectCallback = ConnectIPv4Async;
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        private static async ValueTask<Stream> ConnectIPv4Async(
            SocketsHttpConnectionContext context, CancellationToken cancel)
        {
            string host = context.DnsEndPoint.Host;
            int port = context.DnsEndPoint.Port;
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(
                host, AddressFamily.InterNetwork, cancel).ConfigureAwait(false);
            if (addresses == null || addresses.Length == 0)
                addresses = await Dns.GetHostAddressesAsync(host, cancel).ConfigureAwait(false);
            Exception last = null;
            foreach (IPAddress address in addresses)
            {
                var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true,
                };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, port), cancel)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (Exception ex)
                {
                    last = ex;
                    socket.Dispose();
                    if (cancel.IsCancellationRequested)
                        throw;
                }
            }
            throw last ?? new SocketException((int)SocketError.HostNotFound);
        }

        public PanKind Kind { get { return PanKind.Tianyi; } }
        public string DisplayName { get { return "天翼云盘"; } }

        public PanCapabilities Capabilities
        {
            get
            {
                // 与上游 v2.5.0 注册表声明一致；协调者把天翼加进
                // PanProviderRegistry.CapabilitiesOf 后可改走注册表。
                return new PanCapabilities
                {
                    TransferFree = false,
                    NeedsCaptcha = false,
                    NeedsSignature = true,
                    SupportsPasscode = true,
                    SupportsSubFolder = true,
                    RequiresLogin = true,
                    Note = "网页 Cookie 登录（cloud.189.cn，含 COOKIE_LOGIN_USER，绑定登录 IP）；"
                         + "分享必须先转存到临时目录再取链，下载结束后清理临时目录。",
                };
            }
        }

        public bool IsLoggedIn { get { return TianyiLoginPaste.HasLoginCookie(CookieStr); } }
        public string AccountName { get { return _lastError == "" ? _nick : ""; } }
        public string AccountId { get { return _userId; } }
        public string AvatarUrl { get { return ""; } }
        public string LastError { get { return _lastError; } }
        public PanLoginState LoginState { get { return _loginState; } }

        /// <summary>当前 Cookie（服务端轮换合并后的最新值），供凭据快照回写持久化。</summary>
        public string CookieStr
        {
            get { lock (_cookieLock) return _cookie ?? ""; }
        }

        /// <summary>
        /// 凭据被服务端轮换（Set-Cookie 合并）后触发；订阅方只应做
        /// 「取 <see cref="CookieStr"/> 快照并回写」，不要抛异常。
        /// </summary>
        public event Action CredentialChanged;

        private void RaiseCredentialChanged()
        {
            try { CredentialChanged?.Invoke(); }
            catch { /* 订阅方落盘失败不能炸掉请求流程 */ }
        }

        private string CookieHeader()
        {
            lock (_cookieLock)
            {
                if (_shareCookies.Count == 0)
                    return _cookie;
                var sb = new StringBuilder(_cookie);
                foreach (var kv in _shareCookies)
                    sb.Append("; ").Append(kv.Key).Append('=').Append(kv.Value);
                return sb.ToString();
            }
        }

        private async Task<object> RequestAsync(string path, string query, string formBody,
            CancellationToken cancel)
        {
            string url = _apiBase + "/" + path + ".action"
                + (string.IsNullOrEmpty(query) ? "?" : "?" + query + "&")
                + "noCache=" + (DateTime.UtcNow.Ticks / 10);
            HttpResponseMessage resp;
            try
            {
                using (var req = new HttpRequestMessage(
                    string.IsNullOrEmpty(formBody) ? HttpMethod.Get : HttpMethod.Post, url))
                {
                    if (!string.IsNullOrEmpty(formBody))
                        req.Content = new StringContent(formBody, Encoding.UTF8,
                            "application/x-www-form-urlencoded");
                    req.Headers.TryAddWithoutValidation("User-Agent", TianyiConstants.UserAgent);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json;charset=UTF-8");
                    req.Headers.TryAddWithoutValidation("Sign-Type", "1");
                    req.Headers.TryAddWithoutValidation("Referer", TianyiConstants.Referer);
                    req.Headers.TryAddWithoutValidation("Origin", TianyiConstants.Origin);
                    string cookie = CookieHeader();
                    if (!string.IsNullOrEmpty(cookie))
                        req.Headers.TryAddWithoutValidation("Cookie", cookie);
                    resp = await _http.SendAsync(req, cancel).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                if (cancel.IsCancellationRequested)
                    throw;
                throw new QuarkApiException("天翼请求超时（60s）：" + path);
            }
            catch (Exception ex)
            {
                // 只报接口路径不报完整 URL：query 里有 accessCode（访问码），
                // 不能进日志。ex.Message 过脱敏再拼。
                throw new QuarkApiException("天翼网络请求失败（" + path + "）："
                    + LogRedactor.Redact(ex.Message ?? ""));
            }

            using (resp)
            {
                AcceptSetCookies(resp);
                int status = (int)resp.StatusCode;
                if (status == 401 || (status >= 300 && status < 400))
                    throw new QuarkApiException(
                        "天翼会话已过期（HTTP " + status + "），请重新登录后更新 Cookie",
                        "InvalidSessionKey", null, status);
                string text = await resp.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
                object obj = PanJson.Deserialize(text);
                if (obj == null)
                    throw NonJsonError(text, status);
                string code = PanJson.AsString(PanJson.Get(obj, "res_code"))
                              ?? PanJson.AsString(PanJson.Get(obj, "errorCode"))
                              ?? PanJson.AsString(PanJson.Get(obj, "code")) ?? "";
                bool ok = code == "" || code == "0" || code == "Success" || code == "success";
                if (PanJson.Get(obj, "success") is bool sb && !sb)
                    ok = false;
                if (!ok)
                {
                    string msg = PanJson.AsString(PanJson.Get(obj, "res_message"))
                                 ?? PanJson.AsString(PanJson.Get(obj, "errorMsg"))
                                 ?? PanJson.AsString(PanJson.Get(obj, "message"))
                                 ?? ("天翼接口返回错误码 " + code);
                    // COOKIE_LOGIN_USER 绑定登录出口 IP；不一致时服务端回 check ip error。
                    if (msg.IndexOf("check ip error", StringComparison.OrdinalIgnoreCase) >= 0)
                        msg = "天翼登录 IP 与当前请求 IP 不一致（" + msg
                            + "），请在与 fnOS 相同网络出口重新登录 cloud.189.cn 后更新 Cookie";
                    throw new QuarkApiException(msg, code, null, status);
                }
                return obj;
            }
        }

        /// <summary>
        /// 非 JSON / 空体响应按夸克 <c>ParseApiResponse</c> 口径抛异常：
        /// 带 HTTP 状态码与响应体形状，片段不进文案（可能含直链/令牌）。
        /// </summary>
        internal static QuarkApiException NonJsonError(string body, int httpStatus)
        {
            if (httpStatus == 403)
                return new QuarkApiException(
                    "天翼访问被拒绝（HTTP 403），可能是登录态失效或该操作需要更高权限",
                    null, null, httpStatus);
            if (httpStatus == 412)
                return new QuarkApiException(
                    "天翼请求被拦截（HTTP 412），请稍后重试；若持续出现请重新登录",
                    null, null, httpStatus);
            string text = body ?? "";
            string shape = text.Trim().Length == 0
                ? "响应体为空"
                : (LooksLikeHtml(text) ? "响应体疑似网页而非数据" : "响应体不是 JSON");
            return new QuarkApiException(
                "天翼接口返回异常（HTTP " + httpStatus + "，" + shape
                + "，共 " + text.Length + " 字符）",
                null, null, httpStatus);
        }

        private static bool LooksLikeHtml(string s)
        {
            if (string.IsNullOrEmpty(s))
                return false;
            string head = s.TrimStart();
            return head.StartsWith("<", StringComparison.Ordinal)
                || head.IndexOf("<html", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 解析响应 Set-Cookie，把轮换后的 COOKIE_LOGIN_USER / LOGIN_USER /
        /// JSESSIONID 合并进当前 Cookie 并触发 <see cref="CredentialChanged"/>。
        /// 不写回的话旧 Cookie 很快 InvalidSessionKey（上游实测登录后约 13 分钟作废）。
        /// 空值、删除标记（max-age=0）、非 189.cn 域的 Cookie 一律不收。
        /// </summary>
        private void AcceptSetCookies(HttpResponseMessage resp)
        {
            try
            {
                if (resp == null)
                    return;
                IEnumerable<string> values;
                if (!resp.Headers.TryGetValues("Set-Cookie", out values))
                    return;
                var updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string header in values)
                {
                    if (string.IsNullOrEmpty(header))
                        continue;
                    string[] parts = header.Split(';');
                    string pair = parts[0].Trim();
                    int sep = pair.IndexOf('=');
                    if (sep <= 0)
                        continue;
                    string name = pair.Substring(0, sep).Trim();
                    string value = pair.Substring(sep + 1).Trim();
                    bool rotating = false;
                    foreach (string n in TianyiConstants.RotatingCookieNames)
                        if (string.Equals(name, n, StringComparison.OrdinalIgnoreCase))
                            rotating = true;
                    if (!rotating || string.IsNullOrEmpty(value))
                        continue;
                    bool deleted = false;
                    string domain = null;
                    foreach (string p in parts)
                    {
                        string t = p.Trim();
                        if (t.StartsWith("max-age=0", StringComparison.OrdinalIgnoreCase))
                        {
                            deleted = true;
                            break;
                        }
                        if (t.StartsWith("domain=", StringComparison.OrdinalIgnoreCase))
                            domain = t.Substring(7).Trim().TrimStart('.').ToLowerInvariant();
                    }
                    if (deleted)
                        continue;
                    // 只接受 cloud.189.cn / 189.cn 域（SSO 等无关域不要提升进 API Cookie）。
                    if (domain != null && domain != "cloud.189.cn" && domain != "189.cn")
                        continue;
                    updates[name] = value;
                }
                if (updates.Count == 0)
                    return;

                bool changed = false;
                lock (_cookieLock)
                {
                    var pairs = new List<KeyValuePair<string, string>>();
                    var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (string seg in (_cookie ?? "").Split(';'))
                    {
                        string t = seg.Trim();
                        if (t.Length == 0)
                            continue;
                        int eq = t.IndexOf('=');
                        if (eq <= 0)
                            continue;
                        string k = t.Substring(0, eq).Trim();
                        string v = t.Substring(eq + 1).Trim();
                        if (index.ContainsKey(k))
                            continue;
                        index[k] = pairs.Count;
                        pairs.Add(new KeyValuePair<string, string>(k, v));
                    }
                    foreach (var kv in updates)
                    {
                        int pos;
                        if (index.TryGetValue(kv.Key, out pos))
                            pairs[pos] = new KeyValuePair<string, string>(kv.Key, kv.Value);
                        else
                        {
                            index[kv.Key] = pairs.Count;
                            pairs.Add(kv);
                        }
                    }
                    var sb = new StringBuilder();
                    foreach (var kv in pairs)
                    {
                        if (sb.Length > 0)
                            sb.Append("; ");
                        sb.Append(kv.Key).Append('=').Append(kv.Value);
                    }
                    string merged = sb.ToString();
                    if (!string.Equals(merged, _cookie, StringComparison.Ordinal))
                    {
                        _cookie = merged;
                        changed = true;
                    }
                }
                if (changed)
                    RaiseCredentialChanged();
            }
            catch
            {
                // Set-Cookie 解析失败不影响主流程
            }
        }

        private static bool IsShareInvalid(string code)
        {
            switch (code)
            {
                case "ShareNotFound":
                case "ShareInfoNotFound":
                case "ShareExpired":
                case "ShareExpiredError":
                case "ShareCanceled":
                case "ShareNotFoundFlatDir":
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsAccessCodeError(string code)
        {
            return code == "AccessCodeError" || code == "ShareAccessCodeError"
                   || code == "ShareAccessCodeNotMatch";
        }

        private static List<PanFileEntry> MapEntries(object folderList, object fileList)
        {
            var list = new List<PanFileEntry>();
            foreach (object o in PanJson.AsArray(folderList) ?? new object[0])
                list.Add(MapOne(o, true));
            foreach (object o in PanJson.AsArray(fileList) ?? new object[0])
                list.Add(MapOne(o, false));
            return list;
        }

        private static PanFileEntry MapOne(object o, bool dir)
        {
            string id = PanJson.AsString(PanJson.Get(o, "id"))
                        ?? PanJson.AsString(PanJson.Get(o, "fileId")) ?? "";
            return new PanFileEntry
            {
                Fid = id,
                Name = PanJson.AsString(PanJson.Get(o, "name"))
                       ?? PanJson.AsString(PanJson.Get(o, "fileName")) ?? "",
                Size = PanJson.AsLong(PanJson.Get(o, "size")),
                IsDir = dir,
                Token = id,
                Md5 = PanJson.AsString(PanJson.Get(o, "md5")),
            };
        }

        // ---------------- 分享解析 ----------------

        /// <summary>分享元信息解析结果（shareId + 根条目定位信息）。</summary>
        private sealed class ShareInfo
        {
            public string ShareId = "";
            public string FileId = "";
            public bool IsFolder;
            public string ShareMode = "1";
            public bool NeedAccessCode;
        }

        /// <summary>
        /// 分享码 → shareId：先 getShareInfoByCodeV2，需要访问码时再
        /// checkAccessCode 校验并换 shareId，同时把访问码记成
        /// <c>share_&lt;shareId&gt;</c> Cookie 随后续请求带上（上游实测口径）。
        /// </summary>
        /// <exception cref="PasscodeRequiredException">分享需要访问码但没给。</exception>
        private async Task<ShareInfo> ResolveShareAsync(PanShareRef shareRef,
            CancellationToken cancel)
        {
            object info = await RequestAsync("open/share/getShareInfoByCodeV2",
                "shareCode=" + Uri.EscapeDataString(shareRef.ShareId ?? ""), null, cancel)
                .ConfigureAwait(false);
            var result = new ShareInfo
            {
                ShareId = PanJson.AsString(PanJson.Get(info, "shareId")) ?? "",
                FileId = PanJson.AsString(PanJson.Get(info, "fileId")) ?? "",
                IsFolder = PanJson.AsBool(PanJson.Get(info, "isFolder")),
                ShareMode = PanJson.AsString(PanJson.Get(info, "shareMode")) ?? "1",
                NeedAccessCode = PanJson.AsBool(PanJson.Get(info, "needAccessCode"))
                                 || PanJson.AsInt(PanJson.Get(info, "shareType")) == 3,
            };
            string accessCode = shareRef.Passcode ?? "";
            if (result.NeedAccessCode && accessCode.Length == 0)
                throw new PasscodeRequiredException(
                    "天翼分享需要访问码，请填入访问码后重试");
            if (result.NeedAccessCode || string.IsNullOrEmpty(result.ShareId))
            {
                object chk;
                try
                {
                    chk = await RequestAsync("open/share/checkAccessCode",
                        "shareCode=" + Uri.EscapeDataString(shareRef.ShareId ?? "")
                        + "&accessCode=" + Uri.EscapeDataString(accessCode), null, cancel)
                        .ConfigureAwait(false);
                }
                catch (QuarkApiException ex)
                {
                    string code = PanJson.AsString(ex.Code) ?? "";
                    if (IsAccessCodeError(code))
                        throw new QuarkApiException(
                            accessCode.Length == 0
                                ? "天翼分享需要访问码，请填入访问码后重试"
                                : "天翼分享访问码不正确，请确认后重试",
                            code, null, ex.HttpStatus);
                    throw;
                }
                result.ShareId = PanJson.AsString(chk)
                                 ?? PanJson.AsString(PanJson.Get(chk, "shareId"))
                                 ?? result.ShareId;
            }
            if (!string.IsNullOrEmpty(result.ShareId) && accessCode.Length > 0)
            {
                lock (_cookieLock)
                    _shareCookies["share_" + result.ShareId] = accessCode;
            }
            return result;
        }

        /// <summary>
        /// 列分享目录一层。<paramref name="parentFid"/> 传空/"0" 表示分享根，
        /// 传子目录 fid 表示展开该子目录 —— 递归展开由上层
        /// <c>ShareTreeExpander</c> 逐层调用本方法完成（与其它四家同一接口）。
        /// </summary>
        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            ShareInfo info = await ResolveShareAsync(shareRef, cancel)
                .ConfigureAwait(false);
            bool rootLike = string.IsNullOrEmpty(parentFid) || parentFid == "0";
            string fileId = rootLike ? info.FileId : parentFid;
            bool isFolder = !rootLike || info.IsFolder;
            string accessCode = shareRef.Passcode ?? "";

            var list = new List<PanFileEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int page = 1; page <= 200; page++)
            {
                string q = "fileId=" + Uri.EscapeDataString(fileId)
                    + (isFolder ? "&shareDirFileId=" + Uri.EscapeDataString(fileId) : "")
                    + "&isFolder=" + (isFolder ? "true" : "false")
                    + "&shareId=" + Uri.EscapeDataString(info.ShareId)
                    + "&shareMode=" + Uri.EscapeDataString(info.ShareMode)
                    + "&accessCode=" + Uri.EscapeDataString(accessCode)
                    + "&pageNum=" + page + "&pageSize=" + TianyiConstants.PageSize
                    + "&iconOption=5&orderBy=lastOpTime&descending=true";
                object res = await RequestAsync("open/share/listShareDir", q, null, cancel)
                    .ConfigureAwait(false);
                object ao = PanJson.Get(res, "fileListAO") ?? res;
                List<PanFileEntry> pageEntries = MapEntries(
                    PanJson.Get(ao, "folderList"), PanJson.Get(ao, "fileList"));
                int added = 0;
                foreach (var e in pageEntries)
                    if (seen.Add(e.Fid))
                    {
                        list.Add(e);
                        added++;
                    }
                long count = PanJson.AsLong(PanJson.Get(ao, "count"));
                if (added == 0 || (count > 0 && list.Count >= count))
                    break;
            }
            return list;
        }

        /// <summary>
        /// 默认转存路线：天翼分享先转存到临时目录再取链。
        /// （上游 <c>IPanShareSaver.SaveShareAsync</c>；fnOS Core 补接口后直接挂上。）
        /// </summary>
        public Task<IReadOnlyList<DownloadLink>> SaveShareAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            return GetShareDownloadLinksAsync(shareRef, files, cancel);
        }

        private async Task<(string id, string name)> CreateTempFolderAsync(CancellationToken cancel)
        {
            string rootId = "";
            try
            {
                IReadOnlyList<QuarkFileEntry> root = await ListOwnDirAsync(
                    TianyiConstants.RootFolderId, cancel).ConfigureAwait(false);
                foreach (QuarkFileEntry e in root)
                {
                    if (e.IsDir && string.Equals(e.Name,
                            TianyiConstants.TempRootFolderName, StringComparison.Ordinal))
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
                    TianyiConstants.RootFolderId, TianyiConstants.TempRootFolderName, cancel)
                    .ConfigureAwait(false);

            string name = "t_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string id = await CreateFolderAsync(rootId, name, cancel).ConfigureAwait(false);
            return (id, name);
        }

        private async Task<string> CreateFolderAsync(string parentId, string name,
            CancellationToken cancel)
        {
            object mk = await RequestAsync("open/file/createFolder", null,
                "parentFolderId=" + Uri.EscapeDataString(parentId)
                + "&folderName=" + Uri.EscapeDataString(name), cancel).ConfigureAwait(false);
            string id = PanJson.AsString(PanJson.Get(mk, "id"))
                        ?? PanJson.AsString(PanJson.GetPath(mk, "data", "id")) ?? "";
            if (string.IsNullOrEmpty(id))
                throw new QuarkApiException("天翼临时目录创建失败（服务端未返回目录 id）", "empty");
            return id;
        }

        /// <summary>
        /// 分享取直链（转存路线）：① 根目录 GeZi 下建随机临时子目录；
        /// ② SHARE_SAVE 批量转存；③ 轮询任务完成；④ 在临时目录里按
        /// 名字+大小找副本；⑤ 对副本取个人直链。
        /// <see cref="DownloadLink.Fid"/> 还原为分享源 fid，
        /// <see cref="DownloadLink.StoredFileId"/> 为副本 fid，
        /// <see cref="DownloadLink.StoredId"/> 为临时子目录 id（下载终态后清理）。
        /// 传入的应是已递归展开的文件条目；目录条目请先经 ListShareAsync 展开。
        /// </summary>
        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "分享取直链（需转存）");
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();
            foreach (var f in files)
            {
                if (f.IsDir)
                    throw new QuarkApiException(
                        "天翼分享取直链需要先展开文件夹「" + f.Name + "」再取文件直链", "isdir");
            }

            string tempId = "";
            try
            {
                var temp = await CreateTempFolderAsync(cancel).ConfigureAwait(false);
                tempId = temp.id;

                ShareInfo info = await ResolveShareAsync(shareRef, cancel)
                    .ConfigureAwait(false);
                if (string.IsNullOrEmpty(info.ShareId))
                    throw new QuarkApiException(
                        "天翼分享未返回 shareId（可能缺少访问码）", "share");

                var infos = new List<object>();
                foreach (var f in files)
                    infos.Add(new Dictionary<string, object>
                    {
                        { "fileId", f.Fid }, { "fileName", f.Name }, { "isFolder", 0 },
                    });
                object task = await RequestAsync("open/batch/createBatchTask", null,
                    "type=SHARE_SAVE&taskInfos=" + Uri.EscapeDataString(PanJson.Serialize(infos))
                    + "&targetFolderId=" + Uri.EscapeDataString(tempId)
                    + "&shareId=" + Uri.EscapeDataString(info.ShareId) + "&copyType=1", cancel)
                    .ConfigureAwait(false);
                await WaitBatchAsync(PanJson.AsString(PanJson.Get(task, "taskId")) ?? "",
                    "SHARE_SAVE", files.Count, cancel).ConfigureAwait(false);

                // 副本可见性轮询：按 name+size 匹配，同一副本只认领一次
                // （同名同大小的多个源文件不能都映射到同一副本）。
                var copies = new List<PanFileEntry>();
                var copyToSrc = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int i = 0; i < 8; i++)
                {
                    IReadOnlyList<QuarkFileEntry> dir = await ListOwnDirAsync(tempId, cancel)
                        .ConfigureAwait(false);
                    copies.Clear();
                    copyToSrc.Clear();
                    var claimed = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var f in files)
                    {
                        foreach (var d in dir)
                        {
                            if (d.IsDir || claimed.Contains(d.Fid))
                                continue;
                            if (d.Name == f.Name && (f.Size <= 0 || d.Size == f.Size))
                            {
                                claimed.Add(d.Fid);
                                copies.Add(new PanFileEntry
                                {
                                    Fid = d.Fid, Name = d.Name, Size = d.Size,
                                    IsDir = false, Token = d.Fid, Md5 = f.Md5,
                                });
                                copyToSrc[d.Fid] = f.Fid;
                                break;
                            }
                        }
                    }
                    if (copies.Count >= files.Count)
                        break;
                    await Task.Delay(_pollDelayMs, cancel).ConfigureAwait(false);
                }
                if (copies.Count < files.Count)
                    throw new QuarkApiException(
                        "天翼转存副本未就绪（" + copies.Count + "/" + files.Count
                        + "），请稍后重试", "notready");

                IReadOnlyList<DownloadLink> links = await GetOwnDownloadLinksAsync(copies, cancel)
                    .ConfigureAwait(false);
                foreach (var l in links)
                {
                    string src;
                    if (!string.IsNullOrEmpty(l.Fid) && copyToSrc.TryGetValue(l.Fid, out src))
                    {
                        l.StoredFileId = l.Fid;
                        l.Fid = src;
                    }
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
                        await CleanupStoredAsync(new List<string> { tempId },
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch { /* 转存失败时清理临时目录；清理失败不盖住原始错误。 */ }
                }
                throw;
            }
        }

        private async Task WaitBatchAsync(string taskId, string type, int expectedCount,
            CancellationToken cancel)
        {
            if (string.IsNullOrEmpty(taskId))
                throw new QuarkApiException("天翼批量任务未返回 taskId", "empty");
            for (int i = 0; i < 60; i++)
            {
                object res = await RequestAsync("open/batch/checkBatchTask", null,
                    "taskId=" + Uri.EscapeDataString(taskId) + "&type=" + type, cancel)
                    .ConfigureAwait(false);
                long status = PanJson.AsLong(PanJson.Get(res, "taskStatus"));
                if (status == 4)
                {
                    long failed = PanJson.AsLong(PanJson.Get(res, "failedCount"));
                    if (failed > 0)
                        throw new QuarkApiException(
                            "天翼批量任务部分失败（failedCount=" + failed + "）", "taskfail");
                    long succeeded = PanJson.AsLong(PanJson.Get(res, "successedCount"));
                    if (expectedCount > 0 && succeeded > 0 && succeeded < expectedCount)
                        throw new QuarkApiException(
                            "天翼批量任务未全部成功（" + succeeded + "/" + expectedCount + "）",
                            "taskfail");
                    return;
                }
                if (status == 2)
                    throw new QuarkApiException("天翼目标目录有同名文件", "conflict");
                if (status == -1 || status == 5)
                    throw new QuarkApiException(
                        "天翼批量任务失败（status=" + status + "）", "taskfail");
                await Task.Delay(_pollDelayMs, cancel).ConfigureAwait(false);
            }
            throw new QuarkApiException("天翼批量任务超时，请稍后重试", "timeout");
        }

        /// <summary>取自己网盘内文件的直链（自有文件或转存副本）。</summary>
        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "取直链");
            var links = new List<DownloadLink>();
            if (files == null)
                return links;
            foreach (var f in files)
            {
                object res = await RequestAsync("open/file/getFileDownloadUrl",
                    "fileId=" + Uri.EscapeDataString(f.Fid ?? "") + "&dt=1", null, cancel)
                    .ConfigureAwait(false);
                string url = PanJson.AsString(PanJson.Get(res, "fileDownloadUrl")) ?? "";
                // 签名 URL 保字节：只还原 HTML 转义，不重建 query。
                url = url.Replace("&amp;", "&");
                if (url.StartsWith("http://download.cloud.189.cn",
                        StringComparison.OrdinalIgnoreCase))
                    url = "https://" + url.Substring("http://".Length);
                if (string.IsNullOrEmpty(url))
                    throw new QuarkApiException(
                        "天翼未返回直链（文件「" + f.Name + "」）", "empty");
                links.Add(new DownloadLink
                {
                    Fid = f.Fid, DownloadUrl = url, Name = f.Name, Size = f.Size, Md5 = f.Md5,
                });
            }
            return links;
        }

        /// <summary>
        /// 清理转存临时目录（<see cref="DownloadLink.StoredId"/>）。
        /// 必须由上层在下载终态后调用，取完链立刻删会让 CDN 回源失败。
        /// </summary>
        public async Task CleanupStoredAsync(IList<string> storedIds,
            CancellationToken cancel = default)
        {
            if (storedIds == null || storedIds.Count == 0)
                return;
            await BatchDeleteAsync(storedIds, true, cancel).ConfigureAwait(false);
        }

        /// <summary>把文件从用户网盘删除（批量 DELETE 任务）。</summary>
        public async Task DeleteFilesAsync(IList<string> fileIds,
            CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "删除网盘文件");
            if (fileIds == null || fileIds.Count == 0)
                return;
            await BatchDeleteAsync(fileIds, false, cancel).ConfigureAwait(false);
        }

        private async Task BatchDeleteAsync(IList<string> ids, bool isFolder,
            CancellationToken cancel)
        {
            var infos = new List<object>();
            foreach (string id in ids)
            {
                if (string.IsNullOrEmpty(id))
                    continue;
                infos.Add(new Dictionary<string, object>
                {
                    { "fileId", id }, { "fileName", "" }, { "isFolder", isFolder ? 1 : 0 },
                });
            }
            if (infos.Count == 0)
                return;
            object task = await RequestAsync("open/batch/createBatchTask", null,
                "type=DELETE&taskInfos=" + Uri.EscapeDataString(PanJson.Serialize(infos)),
                cancel).ConfigureAwait(false);
            await WaitBatchAsync(PanJson.AsString(PanJson.Get(task, "taskId")) ?? "",
                "DELETE", 0, cancel).ConfigureAwait(false);
        }

        // ---------------- 自有网盘浏览 ----------------

        /// <summary>
        /// 列自己网盘某目录一层。<paramref name="parentId"/> 传空/"0" 表示根目录
        /// （映射为天翼根 id -11），传子目录 fid 展开子目录。
        /// </summary>
        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            PanLoginGuard.RequireLogin(Kind, IsLoggedIn, "浏览我的网盘");
            var list = new List<QuarkFileEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string folderId = string.IsNullOrEmpty(parentId) || parentId == "0"
                ? TianyiConstants.RootFolderId
                : parentId;
            for (int page = 1; page <= 200; page++)
            {
                object res = await RequestAsync("open/file/listFiles",
                    "folderId=" + Uri.EscapeDataString(folderId)
                    + "&pageNum=" + page + "&pageSize=" + TianyiConstants.PageSize
                    + "&iconOption=5&orderBy=lastOpTime&descending=true&mediaType=0",
                    null, cancel).ConfigureAwait(false);
                object ao = PanJson.Get(res, "fileListAO") ?? res;
                List<PanFileEntry> entries = MapEntries(
                    PanJson.Get(ao, "folderList"), PanJson.Get(ao, "fileList"));
                int added = 0;
                foreach (var e in entries)
                    if (seen.Add(e.Fid))
                    {
                        list.Add(new QuarkFileEntry
                        {
                            Fid = e.Fid, Name = e.Name, Size = e.Size,
                            IsDir = e.IsDir, Token = e.Token,
                        });
                        added++;
                    }
                long count = PanJson.AsLong(PanJson.Get(ao, "count"));
                if (added == 0 || (count > 0 && list.Count >= count) || list.Count >= 10000)
                    break;
            }
            return list;
        }

        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
                return new PanSpaceInfo();
            try
            {
                object res = await RequestAsync("portal/getUserSizeInfo",
                    "needClassification=true", null, cancel).ConfigureAwait(false);
                object cap = PanJson.Get(res, "cloudCapacityInfo") ?? res;
                return new PanSpaceInfo
                {
                    Total = PanJson.AsLong(PanJson.Get(cap, "totalSize")),
                    Used = PanJson.AsLong(PanJson.Get(cap, "usedSize")),
                };
            }
            catch (QuarkApiException ex)
            {
                _lastError = ex.Message;
                return new PanSpaceInfo();
            }
        }

        /// <summary>
        /// 校验登录态并取昵称/用户 id。校验请求本身也会触发服务端
        /// Set-Cookie 轮换，合并后经 <see cref="CredentialChanged"/> 回写，
        /// 这就是天翼的凭据续期通道（没有独立 refresh 接口）。
        /// </summary>
        public async Task<(bool ok, string nick)> ValidateAsync(
            CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
            {
                _loginState = PanLoginState.Expired(
                    "没有 COOKIE_LOGIN_USER Cookie，请登录 cloud.189.cn 后复制完整 Cookie");
                _lastError = _loginState.Reason;
                return (false, "");
            }
            try
            {
                object res = await RequestAsync("open/user/getUserInfoForPortal",
                    null, null, cancel).ConfigureAwait(false);
                _nick = PanJson.AsString(PanJson.Get(res, "nickName"))
                        ?? PanJson.AsString(PanJson.GetPath(res, "userExtResp", "nickName"))
                        ?? PanJson.AsString(PanJson.Get(res, "loginName")) ?? "";
                _userId = PanJson.AsString(PanJson.Get(res, "userId")) ?? "";
                _loginState = PanLoginState.Ok(_nick);
                _lastError = "";
                return (true, _nick);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _loginState = TianyiLoginClassifier.FromException(ex);
                _lastError = _loginState.Reason;
                return (false, "");
            }
        }

        /// <summary>
        /// 轻量探测分享是否有效：只换 shareId（需要访问码且给了码时顺带校验码），
        /// 不列目录。三态语义：网络故障/访问码问题绝不当成「分享失效」。
        /// </summary>
        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            try
            {
                await ResolveShareAsync(shareRef, cancel).ConfigureAwait(false);
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (PasscodeRequiredException)
            {
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = "需要访问码，暂时判断不了",
                };
            }
            catch (QuarkApiException ex)
            {
                string code = PanJson.AsString(ex.Code) ?? "";
                if (IsShareInvalid(code))
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Invalid,
                        Reason = "分享已失效或取消（" + code + "）",
                    };
                if (IsAccessCodeError(code))
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Unknown,
                        Reason = "需要访问码或访问码不正确，暂时判断不了",
                    };
                if (code == "ShareAuditWaiting")
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Unknown,
                        Reason = "分享审核中，稍后再试",
                    };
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
                    Reason = "网络没通：" + LogRedactor.Redact(ex.Message ?? ""),
                };
            }
        }

        /// <summary>
        /// 清理旧版留在根目录的临时转存文件夹（只处理本程序生成的
        /// <c>GeZi临时转存_</c> 前缀，不碰用户目录）。返回清理个数。
        /// （上游 <c>IPanLegacyTempCleaner</c> 同名方法。）
        /// </summary>
        public async Task<int> PurgeLegacyTempFoldersAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
                return 0;
            IReadOnlyList<QuarkFileEntry> root;
            try
            {
                root = await ListOwnDirAsync(TianyiConstants.RootFolderId, cancel)
                    .ConfigureAwait(false);
            }
            catch (QuarkApiException)
            {
                return 0;
            }
            var ids = new List<string>();
            foreach (QuarkFileEntry e in root)
            {
                if (e.IsDir && !string.IsNullOrEmpty(e.Name)
                    && e.Name.StartsWith(TianyiConstants.LegacyTempFolderPrefix,
                        StringComparison.Ordinal))
                    ids.Add(e.Fid);
            }
            if (ids.Count == 0)
                return 0;
            await CleanupStoredAsync(ids, cancel).ConfigureAwait(false);
            return ids.Count;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _http.Dispose();
            _handler.Dispose();
        }
    }
}
