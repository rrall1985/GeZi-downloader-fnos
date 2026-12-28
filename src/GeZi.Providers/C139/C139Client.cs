// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 移植自上游 GeZi-downloader v2.5.0 的 C139 Provider，适配 fnOS/.NET 10：
// 基址可注入（mock 自检）、Set-Cookie 续期回写、错误中文化、递归展开包装。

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

namespace GeZi.Providers.C139
{
    /// <summary>
    /// 中国移动云盘（139/和彩云）客户端。
    /// 个人云明文 JSON + 渠道头 + mcloud-sign；分享走 AES 加密通道。
    /// 登录态是网页 Cookie（authorization Basic 或 auth_token+账号），
    /// 无 refresh_token 体系：续期靠响应 Set-Cookie 轮换合并后经
    /// <see cref="CredentialChanged"/> 回写（与夸克/UC 同口径）。
    /// 凭据只进请求头，绝不进日志/异常消息。
    /// </summary>
    public sealed class C139Client : IPanProvider, IPanLoginStateSource, IPanShareSaver, IPanLegacyTempCleaner
    {
        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _personalBase;
        private readonly string _shareBase;
        private readonly string _userBase;
        private readonly object _credLock = new object();
        private string _cookieHeader;
        private Dictionary<string, string> _cookies;
        private string _authorization;
        private string _account;
        private string _nick;
        private string _lastError = "";
        private PanLoginState _loginState = PanLoginState.Unknown("尚未校验");
        private readonly Dictionary<string, string> _sharePasscodes =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private bool _disposed;

        /// <param name="cookie">网页登录 Cookie 串（粘贴识别见 <see cref="C139LoginPaste"/>）。</param>
        /// <param name="personalBase">个人云 API 根（自检 mock 注入；空 = 生产地址）。</param>
        /// <param name="shareBase">分享 API 根（自检 mock 注入；空 = 生产地址）。</param>
        /// <param name="userBase">用户域 API 根（自检 mock 注入；空 = 生产地址）。</param>
        public C139Client(string cookie = null, string personalBase = null,
            string shareBase = null, string userBase = null)
        {
            _cookieHeader = cookie ?? "";
            _cookies = C139Identity.ParseCookies(_cookieHeader);
            C139Identity.TryResolveAuthorization(_cookies, out _authorization);
            _authorization = _authorization ?? "";
            _account = C139Identity.ExtractAccount(_authorization);
            _nick = C139Identity.NickOf(_cookies);
            _personalBase = TrimBase(personalBase, C139Constants.PersonalBase);
            _shareBase = TrimBase(shareBase, C139Constants.ShareBase);
            _userBase = TrimBase(userBase, C139Constants.UserBase);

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

        private static string TrimBase(string injected, string production)
        {
            return string.IsNullOrEmpty(injected) ? production : injected.TrimEnd('/');
        }

        /// <summary>自检注入进程内假 handler（不走真实 TCP）；生产代码不要用。</summary>
        internal C139Client(string cookie, HttpMessageHandler handler)
            : this(cookie, null, null, null, handler)
        {
        }

        private C139Client(string cookie, string personalBase, string shareBase,
            string userBase, HttpMessageHandler handler)
        {
            _cookieHeader = cookie ?? "";
            _cookies = C139Identity.ParseCookies(_cookieHeader);
            C139Identity.TryResolveAuthorization(_cookies, out _authorization);
            _authorization = _authorization ?? "";
            _account = C139Identity.ExtractAccount(_authorization);
            _nick = C139Identity.NickOf(_cookies);
            _personalBase = TrimBase(personalBase, C139Constants.PersonalBase);
            _shareBase = TrimBase(shareBase, C139Constants.ShareBase);
            _userBase = TrimBase(userBase, C139Constants.UserBase);
            _handler = null;
            _http = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = TimeSpan.FromSeconds(60),
            };
        }

        public PanKind Kind { get { return C139Kind.Value; } }
        public string DisplayName { get { return C139Kind.DisplayName; } }
        public PanCapabilities Capabilities { get { return C139Capabilities.Create(); } }
        public bool IsLoggedIn { get { return !string.IsNullOrEmpty(_authorization); } }
        public string AccountName { get { return string.IsNullOrEmpty(_nick) ? _account : _nick; } }
        public string AccountId { get { return _account; } }
        public string AvatarUrl { get { return ""; } }
        public string LastError { get { return _lastError; } }
        public PanLoginState LoginState { get { return _loginState; } }

        /// <summary>当前 Cookie 串（Set-Cookie 续期合并后为最新值，供上层回写持久化）。</summary>
        public string CookieStr { get { lock (_credLock) return _cookieHeader; } }

        /// <summary>凭据被服务端轮换（Set-Cookie）时触发；订阅方只应取快照回写，不要抛异常。</summary>
        public event Action CredentialChanged;

        private void RaiseCredentialChanged()
        {
            try { CredentialChanged?.Invoke(); }
            catch { /* 订阅方落盘失败不能炸掉请求流程 */ }
        }

        private static DateTime BeijingNow { get { return DateTime.UtcNow.AddHours(8); } }

        private void RequireLogin(string operation)
        {
            if (IsLoggedIn)
                return;
            throw new QuarkApiException(
                "移动云盘未登录：" + operation + "需要登录态。"
                + "请先在「登录」页粘贴移动云盘 Cookie 登录后再试。");
        }

        /// <summary>合并响应 Set-Cookie（续期）；有变化才重解析身份并通知回写。</summary>
        private void CaptureSetCookies(HttpResponseMessage resp)
        {
            IEnumerable<string> headers;
            if (resp == null || !resp.Headers.TryGetValues("Set-Cookie", out headers))
                return;
            bool changed = false;
            lock (_credLock)
            {
                List<string> keys = C139Identity.MergeSetCookies(_cookies, headers);
                if (keys.Count > 0)
                {
                    // auth_token 被轮换时同步重建 authorization，否则旧 Basic
                    // 凭据会盖住新 token，续期等于没续。
                    string newToken;
                    if (keys.Contains("auth_token")
                        && _cookies.TryGetValue("auth_token", out newToken)
                        && !string.IsNullOrEmpty(_account))
                    {
                        _cookies["authorization"] =
                            C139Identity.BuildAuthorization(_account, newToken);
                    }
                    _cookieHeader = C139Identity.BuildCookieHeader(_cookies);
                    string auth;
                    if (C139Identity.TryResolveAuthorization(_cookies, out auth)
                        && !string.IsNullOrEmpty(auth))
                    {
                        _authorization = auth;
                        _account = C139Identity.ExtractAccount(auth);
                    }
                    string nick = C139Identity.NickOf(_cookies);
                    if (!string.IsNullOrEmpty(nick))
                        _nick = nick;
                    changed = true;
                }
            }
            if (changed)
                RaiseCredentialChanged();
        }

        private string CookieValue(string key)
        {
            lock (_credLock)
            {
                string v;
                return _cookies.TryGetValue(key, out v) ? v : null;
            }
        }

        // ---------------- 个人云（明文 + 渠道头 + sign） ----------------

        private async Task<object> PostPersonalAsync(string path, Dictionary<string, object> body,
            bool withCookieSkey, CancellationToken cancel)
        {
            string plain = PanJson.Serialize(body);
            using (var req = new HttpRequestMessage(HttpMethod.Post, _personalBase + path))
            {
                req.Content = new StringContent(plain, Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("User-Agent", C139Constants.PcUserAgent);
                req.Headers.TryAddWithoutValidation("Authorization", _authorization);
                req.Headers.TryAddWithoutValidation("mcloud-sign",
                    C139Crypto.SignHeader(plain, BeijingNow, C139Crypto.NewRandom16()));
                req.Headers.TryAddWithoutValidation("x-yun-channel-source", C139Constants.ChannelSource);
                req.Headers.TryAddWithoutValidation("x-yun-app-channel", C139Constants.ChannelSource);
                req.Headers.TryAddWithoutValidation("x-huawei-channelSrc", C139Constants.ChannelSource);
                req.Headers.TryAddWithoutValidation("mcloud-version", C139Constants.McloudVersion);
                req.Headers.TryAddWithoutValidation("mcloud-client", C139Constants.McloudClient);
                req.Headers.TryAddWithoutValidation("mcloud-channel", C139Constants.McloudChannel);
                req.Headers.TryAddWithoutValidation("mcloud-route", C139Constants.McloudRoute);
                req.Headers.TryAddWithoutValidation("x-yun-module-type", C139Constants.ModuleType);
                req.Headers.TryAddWithoutValidation("x-yun-api-version", C139Constants.ApiVersion);
                req.Headers.TryAddWithoutValidation("x-yun-svc-type", C139Constants.SvcType);
                req.Headers.TryAddWithoutValidation("x-SvcType", C139Constants.SvcType);
                req.Headers.TryAddWithoutValidation("caller", "web");
                req.Headers.TryAddWithoutValidation("x-inner-ntwk", "2");
                req.Headers.TryAddWithoutValidation("CMS-DEVICE", "default");
                req.Headers.TryAddWithoutValidation("x-m4c-src", C139Constants.M4cSrc);
                req.Headers.TryAddWithoutValidation("x-m4c-caller", C139Constants.M4cCaller);
                req.Headers.TryAddWithoutValidation("X-Deviceinfo", C139Constants.DeviceInfo);
                req.Headers.TryAddWithoutValidation("x-yun-client-info", C139Constants.ClientInfo);
                req.Headers.TryAddWithoutValidation("INNER-HCY-ROUTER-HTTPS", "1");
                req.Headers.TryAddWithoutValidation("Origin", C139Constants.Origin);
                req.Headers.TryAddWithoutValidation("Referer", C139Constants.Referer);
                if (withCookieSkey)
                {
                    req.Headers.TryAddWithoutValidation("Cookie", CookieStr);
                    string skey = CookieValue("skey");
                    if (!string.IsNullOrEmpty(skey))
                        req.Headers.TryAddWithoutValidation("mcloud-skey", skey);
                }
                return await SendAndParseAsync(req, "移动云盘个人云请求", cancel).ConfigureAwait(false);
            }
        }

        private async Task<object> SendAndParseAsync(
            HttpRequestMessage req, string scene, CancellationToken cancel)
        {
            using (HttpResponseMessage resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
            {
                CaptureSetCookies(resp);
                string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                int status = (int)resp.StatusCode;
                if (!resp.IsSuccessStatusCode)
                    throw C139Errors.FromHttpStatus(status, scene);
                object obj = PanJson.Deserialize(text);
                if (obj == null)
                    throw C139Errors.FromNonJson(status, scene);
                string code = PanJson.AsString(PanJson.Get(obj, "code"))
                              ?? PanJson.AsString(PanJson.Get(obj, "resultCode"));
                if (!C139Rules.IsSuccess(code))
                {
                    string desc = PanJson.AsString(PanJson.Get(obj, "desc"))
                                  ?? PanJson.AsString(PanJson.Get(obj, "message"));
                    throw C139Errors.FromBusinessCode(code, desc, status, scene);
                }
                return obj;
            }
        }

        // ---------------- 分享（AES 通道） ----------------

        private Task<object> PostShareAsync(string path, string reqKey,
            Dictionary<string, object> inner, bool authenticated, CancellationToken cancel)
        {
            var envelope = new Dictionary<string, object> { { reqKey, inner } };
            return PostShareEnvelopeAsync(path, envelope, authenticated, cancel);
        }

        private async Task<object> PostShareEnvelopeAsync(string path,
            Dictionary<string, object> envelope, bool authenticated, CancellationToken cancel)
        {
            string plain = PanJson.Serialize(envelope);
            string body = C139Crypto.EncryptShare(plain);
            using (var req = new HttpRequestMessage(HttpMethod.Post, _shareBase + path))
            {
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                req.Headers.TryAddWithoutValidation("User-Agent", C139Constants.MobileUserAgent);
                req.Headers.TryAddWithoutValidation("hcy-cool-flag", "1");
                req.Headers.TryAddWithoutValidation("x-deviceinfo", C139Constants.ShareDeviceInfo);
                req.Headers.TryAddWithoutValidation("x-huawei-channelsrc", C139Constants.ShareChannelSrc);
                req.Headers.TryAddWithoutValidation("x-mm-source", C139Constants.ShareMmSource);
                req.Headers.TryAddWithoutValidation("Origin", C139Constants.Origin);
                req.Headers.TryAddWithoutValidation("Referer", C139Constants.Referer);
                if (authenticated)
                {
                    // mcloud-sign 签的是**实际发送的密文 body**（不是明文），
                    // 拿明文签名 dlFromOutLinkV3 鉴权不过（上游 2026-12-22 实测）。
                    req.Headers.TryAddWithoutValidation("Authorization", _authorization);
                    req.Headers.TryAddWithoutValidation("mcloud-sign",
                        C139Crypto.SignHeader(body, BeijingNow, C139Crypto.NewRandom16()));
                    string skey = CookieValue("skey");
                    if (!string.IsNullOrEmpty(skey))
                        req.Headers.TryAddWithoutValidation("mcloud-skey", skey);
                    string authToken = CookieValue("auth_token");
                    if (!string.IsNullOrEmpty(authToken))
                        req.Headers.TryAddWithoutValidation("x-m4c-token", authToken);
                    string encAccount = CookieValue("ORCHES-I-ACCOUNT-ENCRYPT");
                    if (!string.IsNullOrEmpty(encAccount))
                        req.Headers.TryAddWithoutValidation("x-m4c-account", encAccount);
                }
                using (HttpResponseMessage resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                {
                    CaptureSetCookies(resp);
                    string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    int status = (int)resp.StatusCode;
                    if (!resp.IsSuccessStatusCode)
                        throw C139Errors.FromHttpStatus(status, "移动云盘分享请求");
                    string decoded = C139Crypto.DecryptShare(text);
                    object obj = PanJson.Deserialize(decoded ?? text);
                    if (obj == null)
                        throw C139Errors.FromNonJson(status, "移动云盘分享");
                    string code = PanJson.AsString(PanJson.Get(obj, "resultCode"))
                                  ?? PanJson.AsString(PanJson.Get(obj, "code"));
                    bool ok = C139Rules.IsSuccess(code) || PanJson.AsBool(PanJson.Get(obj, "success"));
                    if (!ok)
                    {
                        string desc = PanJson.AsString(PanJson.Get(obj, "desc"))
                                      ?? PanJson.AsString(PanJson.Get(obj, "message"));
                        throw C139Errors.FromBusinessCode(code, desc, status, "移动云盘分享请求");
                    }
                    return PanJson.Get(obj, "data") ?? obj;
                }
            }
        }

        private async Task<string> SharePasscodeAsync(PanShareRef shareRef, CancellationToken cancel)
        {
            if (shareRef.HasPasscode)
                return shareRef.Passcode;
            string cached;
            lock (_sharePasscodes)
            {
                if (_sharePasscodes.TryGetValue(shareRef.ShareId, out cached))
                    return cached;
            }
            var inner = new Dictionary<string, object>
            {
                { "linkID", shareRef.ShareId }, { "isPasswd", 1 }, { "account", "" },
            };
            object data = await PostShareAsync("/IOutLink/getOutLinkGeneral",
                "getOutLinkGeneralReq", inner, false, cancel).ConfigureAwait(false);
            object general = PanJson.GetPath(data, "getOutLinkGeneralResp", "outLinkGeneral");
            object[] arr = PanJson.AsArray(general);
            string pwd = arr != null && arr.Length > 0
                ? PanJson.AsString(PanJson.Get(arr[0], "passwd")) ?? ""
                : "";
            lock (_sharePasscodes)
                _sharePasscodes[shareRef.ShareId] = pwd;
            return pwd;
        }

        // ---------------- IPanProvider：分享 ----------------

        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            string pwd = await SharePasscodeAsync(shareRef, cancel).ConfigureAwait(false);
            var list = new List<PanFileEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int bNum = 1;
            while (bNum <= 20000)
            {
                var inner = new Dictionary<string, object>
                {
                    { "account", "" },
                    { "linkID", shareRef.ShareId },
                    { "passwd", pwd },
                    { "caSrt", 1 }, { "coSrt", 1 }, { "srtDr", 0 },
                    { "pCaID", C139Rules.NormalizeShareParentId(parentFid) },
                    { "bNum", bNum }, { "eNum", bNum + 199 },
                };
                object data = await PostShareAsync("/IOutLink/getOutLinkInfoV6",
                    "getOutLinkInfoReq", inner, false, cancel).ConfigureAwait(false);
                object resp = PanJson.Get(data, "getOutLinkInfoResp") ?? data;
                List<PanFileEntry> page = C139Rules.MergeShareEntries(
                    PanJson.Get(resp, "caLst"), PanJson.Get(resp, "coLst"));
                int added = 0;
                foreach (var e in page)
                    if (seen.Add(e.Fid))
                    {
                        list.Add(e);
                        added++;
                    }
                if (added == 0 || page.Count == 0)
                    break;
                bNum += 200;
            }
            return list;
        }

        /// <summary>递归展开分享目录树（复用四家共用的 ShareTreeExpander，相对路径/深度口径一致）。</summary>
        public Task<ShareTreeResult> ListShareRecursiveAsync(
            PanShareRef shareRef, string rootFid = "0",
            ShareTreeOptions options = null, CancellationToken cancel = default)
        {
            return ShareTreeExpander.ExpandAsync(this, shareRef, rootFid, options, cancel);
        }

        /// <summary>免转存取直链：dlFromOutLinkV3 直接回 OBS 预签名 redrUrl（约 900 秒）。</summary>
        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            RequireLogin("分享取直链");
            var links = new List<DownloadLink>();
            if (files == null)
                return links;
            foreach (var f in files)
            {
                var inner = new Dictionary<string, object>
                {
                    { "account", _account },
                    { "linkID", shareRef.ShareId },
                    { "coIDLst", new Dictionary<string, object> { { "item", new[] { f.Fid } } } },
                    { "commonAccountInfo", new Dictionary<string, object>
                        { { "account", _account }, { "accountType", 1 } } },
                };
                object data = await PostShareAsync("/IOutLink/dlFromOutLinkV3",
                    "dlFromOutLinkReqV3", inner, true, cancel).ConfigureAwait(false);
                string url = PanJson.AsString(PanJson.Get(data, "redrUrl"));
                if (string.IsNullOrEmpty(url))
                    throw new QuarkApiException("移动云盘分享未返回直链（redrUrl 为空）", "empty");
                links.Add(new DownloadLink
                {
                    Fid = f.Fid,
                    DownloadUrl = url,
                    Name = string.IsNullOrEmpty(f.Name)
                        ? (PanJson.AsString(PanJson.Get(data, "coName")) ?? f.Fid)
                        : f.Name,
                    Size = f.Size > 0 ? f.Size : PanJson.AsLong(PanJson.Get(data, "coSize")),
                });
            }
            return links;
        }

        /// <summary>
        /// 转存兜底路线：分享先转存到个人云 GeZi/t_临时目录，再走个人云
        /// /file/getDownloadUrl 取链。免转存失败（风控/接口变动）时上层可改走这里；
        /// StoredId=临时目录，下载结束后由 CleanupStoredAsync 清理。
        /// </summary>
        public async Task<IReadOnlyList<DownloadLink>> SaveShareAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            RequireLogin("分享转存");
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();
            (string tempId, string tempName) = await CreateTempFolderAsync(cancel).ConfigureAwait(false);
            try
            {
                var contentInfoList = new List<string>();
                var catalogInfoList = new List<string>();
                foreach (var f in files)
                {
                    if (f.IsDir) catalogInfoList.Add(f.Fid);
                    else contentInfoList.Add("/" + f.Fid);
                }
                var common = new Dictionary<string, object>
                {
                    { "account", _account }, { "accountType", 1 },
                };
                var req = new Dictionary<string, object>
                {
                    { "createOuterLinkBatchOprTaskReq", new Dictionary<string, object>
                        {
                            { "msisdn", _account },
                            { "ownerAccount", "" },
                            { "taskType", 1 },
                            { "taskInfo", new Dictionary<string, object>
                                {
                                    { "contentInfoList", contentInfoList },
                                    { "catalogInfoList", catalogInfoList },
                                    { "newCatalogID", tempId },
                                    { "linkID", shareRef.ShareId },
                                    { "newCatalogName", tempName },
                                    { "needPassword", true },
                                }
                            },
                            { "linkID", shareRef.ShareId },
                            { "needPassword", true },
                        }
                    },
                    { "commonAccountInfo", common },
                };
                object data = await PostShareEnvelopeAsync(
                    "/IBatchOprTask/createOuterLinkBatchOprTask", req, true, cancel).ConfigureAwait(false);
                string taskId = PanJson.AsString(PanJson.Get(data, "taskID"))
                                ?? PanJson.AsString(PanJson.GetPath(data, "data", "taskID")) ?? "";
                if (string.IsNullOrEmpty(taskId))
                    throw new QuarkApiException("移动云盘转存未返回任务 ID", "empty");

                var rstIds = new Dictionary<string, string>(StringComparer.Ordinal);
                bool done = false;
                for (int i = 0; i < C139Constants.TaskPollMax; i++)
                {
                    var q = new Dictionary<string, object>
                    {
                        { "queryBatchOprTaskDetailReq", new Dictionary<string, object>
                            {
                                { "taskID", taskId },
                                { "msisdn", _account },
                                { "commonAccountInfo", common },
                            }
                        },
                        { "commonAccountInfo", common },
                    };
                    object qd = await PostShareEnvelopeAsync(
                        "/IBatchOprTask/queryBatchOprTaskDetail", q, true, cancel).ConfigureAwait(false);
                    object task = PanJson.Get(qd, "batchOprTask")
                                  ?? PanJson.GetPath(qd, "data", "batchOprTask");
                    string status = PanJson.AsString(PanJson.Get(task, "taskStatus")) ?? "";
                    long progress = PanJson.AsLong(PanJson.Get(task, "progress"));
                    if (C139Rules.TransferFailed(status))
                        throw new QuarkApiException(
                            "移动云盘转存任务失败（状态 " + status + "）", "taskfail");
                    if (C139Rules.TransferFinished(status, progress)
                        || status == "succeed" || status == "success")
                    {
                        object[] entries = PanJson.AsArray(PanJson.GetPath(qd, "contentList", "idRspInfo"))
                                           ?? PanJson.AsArray(PanJson.GetPath(qd, "data", "contentList", "idRspInfo"))
                                           ?? new object[0];
                        foreach (object e in entries)
                        {
                            string reason = PanJson.AsString(PanJson.Get(e, "reason")) ?? "";
                            if (reason != "0" && reason != "0000")
                                throw new QuarkApiException(
                                    "移动云盘部分文件转存失败（reason=" + reason + "）", "partial");
                            string src = PanJson.AsString(PanJson.Get(e, "srcId")) ?? "";
                            string rst = PanJson.AsString(PanJson.Get(e, "rstId")) ?? "";
                            if (!string.IsNullOrEmpty(src) && !string.IsNullOrEmpty(rst))
                                rstIds[src] = rst;
                        }
                        done = true;
                        break;
                    }
                    await Task.Delay(C139Constants.TaskPollMs, cancel).ConfigureAwait(false);
                }
                if (!done || rstIds.Count == 0)
                    throw new QuarkApiException("移动云盘转存任务超时或未返回文件 ID", "timeout");

                var links = new List<DownloadLink>();
                foreach (var f in files)
                {
                    if (f.IsDir) continue;
                    string rst;
                    if (!rstIds.TryGetValue(f.Fid, out rst) || string.IsNullOrEmpty(rst))
                        throw new QuarkApiException(
                            "移动云盘转存未确认文件「" + f.Name + "」", "partial");
                    links.Add(await OwnLinkAsync(f.Fid, rst, f.Name, f.Size, cancel)
                        .ConfigureAwait(false));
                    links[links.Count - 1].StoredId = tempId;
                    links[links.Count - 1].StoredFileId = rst;
                }
                return links;
            }
            catch
            {
                try { await DeleteFilesAsync(new List<string> { tempId }, CancellationToken.None).ConfigureAwait(false); }
                catch { /* 转存失败时清理临时目录；清理失败不盖住原始错误。 */ }
                throw;
            }
        }

        private async Task<(string id, string name)> CreateTempFolderAsync(CancellationToken cancel)
        {
            string rootId = "";
            try
            {
                IReadOnlyList<QuarkFileEntry> root = await ListOwnDirAsync("0", cancel).ConfigureAwait(false);
                foreach (QuarkFileEntry e in root)
                {
                    if (e.IsDir && string.Equals(e.Name, C139Rules.TempRootFolderName, StringComparison.Ordinal))
                    {
                        rootId = e.Fid;
                        break;
                    }
                }
            }
            catch (QuarkApiException)
            {
                // 列根目录失败不阻断转存：下面仍会尝试建 GeZi；最坏残留一个空目录。
            }
            if (string.IsNullOrEmpty(rootId))
                rootId = await CreateFolderAsync(null, C139Rules.TempRootFolderName, cancel).ConfigureAwait(false);

            string name = "t_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            string id = await CreateFolderAsync(rootId, name, cancel).ConfigureAwait(false);
            return (id, name);
        }

        private async Task<string> CreateFolderAsync(string parentId, string name, CancellationToken cancel)
        {
            string[] parents = string.IsNullOrEmpty(parentId) ? new[] { "/", "root" } : new[] { parentId };
            for (int i = 0; i < parents.Length; i++)
            {
                string parent = parents[i];
                try
                {
                    object res = await PostPersonalAsync("/file/create", new Dictionary<string, object>
                    {
                        { "parentFileId", parent },
                        { "name", name },
                        { "description", "" },
                        { "type", "folder" },
                        { "fileRenameMode", "force_rename" },
                    }, false, cancel).ConfigureAwait(false);
                    object d = PanJson.Get(res, "data");
                    string id = PanJson.AsString(PanJson.Get(d, "fileId"))
                                ?? PanJson.AsString(PanJson.Get(res, "fileId")) ?? "";
                    if (!string.IsNullOrEmpty(id))
                        return id;
                }
                catch (QuarkApiException) when (i < parents.Length - 1)
                {
                    // 根目录 id 两种口径（"/" 与 "root"）都试。
                }
            }
            throw new QuarkApiException("移动云盘临时目录创建失败", "empty");
        }

        // ---------------- IPanProvider：自有网盘 ----------------

        private async Task<DownloadLink> OwnLinkAsync(
            string fid, string fileId, string name, long size, CancellationToken cancel)
        {
            object res = await PostPersonalAsync("/file/getDownloadUrl",
                new Dictionary<string, object> { { "fileId", fileId } }, false, cancel)
                .ConfigureAwait(false);
            object data = PanJson.Get(res, "data");
            string url = PanJson.AsString(PanJson.Get(data, "url"))
                         ?? PanJson.AsString(PanJson.Get(data, "downloadUrl"));
            if (string.IsNullOrEmpty(url))
                throw new QuarkApiException("移动云盘未返回下载地址", "empty");
            return new DownloadLink
            {
                Fid = fid,
                DownloadUrl = url,
                Name = name,
                Size = size > 0 ? size : PanJson.AsLong(PanJson.Get(data, "size")),
            };
        }

        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            RequireLogin("取直链");
            var links = new List<DownloadLink>();
            if (files == null)
                return links;
            foreach (var f in files)
                links.Add(await OwnLinkAsync(f.Fid, f.Fid, f.Name, f.Size, cancel)
                    .ConfigureAwait(false));
            return links;
        }

        public async Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            await DeleteFilesAsync(storedIds, cancel).ConfigureAwait(false);
        }

        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            if (fileIds == null || fileIds.Count == 0)
                return;
            RequireLogin("删除/清理");
            object res = await PostPersonalAsync("/recyclebin/batchTrash",
                new Dictionary<string, object> { { "fileIds", fileIds } }, false, cancel)
                .ConfigureAwait(false);
            string taskId = PanJson.AsString(PanJson.GetPath(res, "data", "taskId"));
            if (!string.IsNullOrEmpty(taskId))
                await WaitTaskAsync(taskId, cancel).ConfigureAwait(false);
        }

        private async Task WaitTaskAsync(string taskId, CancellationToken cancel)
        {
            for (int i = 0; i < C139Constants.TaskPollMax; i++)
            {
                object res = await PostPersonalAsync("/task/get",
                    new Dictionary<string, object> { { "taskId", taskId } }, false, cancel)
                    .ConfigureAwait(false);
                object info = PanJson.GetPath(res, "data", "taskInfo");
                string status = PanJson.AsString(PanJson.Get(info, "status"));
                long progress = PanJson.AsLong(PanJson.Get(info, "progress"));
                if (C139Rules.TaskFinished(status, progress))
                    return;
                if (C139Rules.TaskFailed(status))
                    throw new QuarkApiException("移动云盘异步任务失败（状态 " + status + "）", status);
                await Task.Delay(C139Constants.TaskPollMs, cancel).ConfigureAwait(false);
            }
            throw new QuarkApiException("移动云盘异步任务超时未完成", "timeout");
        }

        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            RequireLogin("浏览我的网盘");
            var list = new List<QuarkFileEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            // 根目录两种口径（"/" 与 "root"）都试：界面传 "0"/"root" 也归一化到根。
            string parent = string.IsNullOrEmpty(parentId) ? "/" : parentId;
            bool rootLike = parent == "0" || parent == "root" || parent == "/";
            if (rootLike)
                parent = "/";
            bool rootRetried = false;
            for (int page = 0; page < 100; page++)
            {
                var body = new Dictionary<string, object>
                {
                    { "pageInfo", new Dictionary<string, object>
                        { { "pageSize", 100 }, { "pageCursor", cursor } } },
                    { "orderBy", "updated_at" },
                    { "orderDirection", "DESC" },
                    { "parentFileId", parent },
                    { "imageThumbnailStyleList", new[] { "Small", "Large" } },
                };
                object res;
                try
                {
                    res = await PostPersonalAsync("/file/list", body, false, cancel)
                        .ConfigureAwait(false);
                }
                catch (QuarkApiException ex)
                {
                    // 根目录 id 两份参考不一致（"/" vs "root"）：首页失败且非登录问题时换另一种试一次。
                    if (!rootRetried && page == 0 && rootLike
                        && !C139Rules.IsLoginExpiredCode(
                            ex.Code == null ? null : ex.Code.ToString()))
                    {
                        rootRetried = true;
                        parent = parent == "/" ? "root" : "/";
                        page--;
                        continue;
                    }
                    throw;
                }
                object data = PanJson.Get(res, "data");
                foreach (object o in PanJson.AsArray(PanJson.Get(data, "items")) ?? new object[0])
                {
                    PanFileEntry e = C139Rules.MapOwnEntry(o);
                    if (string.IsNullOrEmpty(e.Fid) || !seen.Add(e.Fid))
                        continue;
                    list.Add(new QuarkFileEntry
                    {
                        Fid = e.Fid, Name = e.Name, Size = e.Size, IsDir = e.IsDir, Token = e.Token,
                    });
                }
                string next = PanJson.AsString(PanJson.Get(data, "nextPageCursor"));
                if (C139Rules.CursorEnded(next) || next == cursor)
                    break;
                cursor = next;
            }
            return list;
        }

        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
                return new PanSpaceInfo();
            try
            {
                string plain = PanJson.Serialize(new Dictionary<string, object>
                    { { "userDomainId", CookieValue("ud_id") ?? "" } });
                using (var req = new HttpRequestMessage(HttpMethod.Post,
                    _userBase + "/user/disk/quota/detail"))
                {
                    req.Content = new StringContent(plain, Encoding.UTF8, "application/json");
                    req.Headers.TryAddWithoutValidation("User-Agent", C139Constants.PcUserAgent);
                    req.Headers.TryAddWithoutValidation("Authorization", _authorization);
                    req.Headers.TryAddWithoutValidation("Cookie", CookieStr);
                    string skey = CookieValue("skey");
                    if (!string.IsNullOrEmpty(skey))
                        req.Headers.TryAddWithoutValidation("mcloud-skey", skey);
                    req.Headers.TryAddWithoutValidation("mcloud-sign",
                        C139Crypto.SignHeader(plain, BeijingNow, C139Crypto.NewRandom16()));
                    req.Headers.TryAddWithoutValidation("Referer", C139Constants.Referer);
                    object res = await SendAndParseAsync(req, "移动云盘容量查询", cancel)
                        .ConfigureAwait(false);
                    object data = PanJson.Get(res, "data") ?? res;
                    // 容量单位是 MB。
                    const long Mb = 1024L * 1024L;
                    return new PanSpaceInfo
                    {
                        Total = PanJson.AsLong(PanJson.Get(data, "diskSize")) * Mb,
                        Used = PanJson.AsLong(PanJson.Get(data, "usedSize")) * Mb,
                    };
                }
            }
            catch (QuarkApiException ex)
            {
                _lastError = ex.Message;
                return new PanSpaceInfo();
            }
        }

        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn)
            {
                _loginState = PanLoginState.Expired(
                    "没有可用 Cookie（authorization 缺失），请粘贴移动云盘登录 Cookie");
                _lastError = _loginState.Reason;
                return (false, "");
            }
            try
            {
                await PostPersonalAsync("/file/list", new Dictionary<string, object>
                {
                    { "pageInfo", new Dictionary<string, object>
                        { { "pageSize", 1 }, { "pageCursor", null } } },
                    { "parentFileId", "/" },
                }, false, cancel).ConfigureAwait(false);
                _loginState = PanLoginState.Ok(AccountName);
                _lastError = "";
                return (true, AccountName);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _loginState = C139LoginClassifier.FromException(ex);
                _lastError = _loginState.Reason;
                return (false, "");
            }
        }

        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            try
            {
                var inner = new Dictionary<string, object>
                {
                    { "linkID", shareRef.ShareId }, { "isPasswd", 1 }, { "account", "" },
                };
                await PostShareAsync("/IOutLink/getOutLinkGeneral",
                    "getOutLinkGeneralReq", inner, false, cancel).ConfigureAwait(false);
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (PasscodeRequiredException)
            {
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = "需要提取码或提取码不正确，暂时判断不了",
                };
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
                    Reason = "网络没通：" + ex.Message,
                };
            }
        }

        public async Task<int> PurgeLegacyTempFoldersAsync(CancellationToken cancel = default)
        {
            if (!IsLoggedIn) return 0;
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
            if (ids.Count == 0) return 0;
            await CleanupStoredAsync(ids, cancel).ConfigureAwait(false);
            return ids.Count;
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _http.Dispose();
            if (_handler != null)
                _handler.Dispose();
        }
    }
}
