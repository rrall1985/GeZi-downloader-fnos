// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// PikPak Provider 离线自测：纯函数（签名/打包串/粘贴识别/分享链接/
// 错误中文化/登录态分类/下载头）+ MockHttpServer 契约（游客分享分页、
// 子目录、续期轮换、校验、转存取链、我的网盘、容量、删除/清理、
// 账密登录）。全部假数据，不联网、不需要真实账号。
// 注册方式（宿主接入时在 Program.cs 加一行，本文件不自注册）：
//   Run("pikpak", TestPikPak);

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.PikPak;
using GeZi.Providers.Shared;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static void TestPikPak()
        {
            TestPikPakPure();
            TestPikPakContract();
        }

        private static void TestPikPakPure()
        {
            // ── captcha_sign：确定性 + 形态（"1." + 32 hex）──
            string sign = PikPakProtocol.CaptchaSign("dev-abc", "1700000000000");
            Check("pikpak.sign.shape",
                sign.StartsWith("1.", StringComparison.Ordinal) && sign.Length == 34,
                sign);
            Check("pikpak.sign.deterministic",
                sign == PikPakProtocol.CaptchaSign("dev-abc", "1700000000000"));
            Check("pikpak.sign.device_matters",
                sign != PikPakProtocol.CaptchaSign("dev-xyz", "1700000000000"));
            string webSign = PikPakProtocol.WebCaptchaSign("dev-abc");
            Check("pikpak.sign.web_shape",
                webSign.StartsWith("1.", StringComparison.Ordinal) && webSign.Length == 34
                && webSign != sign, webSign);

            // ── 凭据打包串 ──
            var ppw = PikPakProtocol.UnpackCredential("ppw:rt-web|dev-web|sub1|ck0.cap", "");
            Check("pikpak.cred.ppw4",
                ppw.WebClient && ppw.RefreshToken == "rt-web"
                && ppw.DeviceId == "dev-web" && ppw.Sub == "sub1"
                && ppw.CaptchaToken == "ck0.cap");
            Check("pikpak.cred.ppw_roundtrip",
                PikPakProtocol.PackCredential(ppw) == "ppw:rt-web|dev-web|sub1|ck0.cap");
            var ppw3Cap = PikPakProtocol.UnpackCredential("ppw:rt-web|dev-web|ck0.cap", "");
            Check("pikpak.cred.ppw3_captcha",
                ppw3Cap.CaptchaToken == "ck0.cap" && ppw3Cap.Sub == "");
            var ppw3Sub = PikPakProtocol.UnpackCredential("ppw:rt-web|dev-web|sub1", "");
            Check("pikpak.cred.ppw3_sub",
                ppw3Sub.Sub == "sub1" && ppw3Sub.CaptchaToken == "");
            var pprt = PikPakProtocol.UnpackCredential("pprt:rt-android", "dev-saved");
            Check("pikpak.cred.pprt",
                !pprt.WebClient && pprt.RefreshToken == "rt-android"
                && pprt.DeviceId == "dev-saved"
                && PikPakProtocol.PackCredential(pprt) == "pprt:rt-android");
            var bare = PikPakProtocol.UnpackCredential("rt-bare", "");
            Check("pikpak.cred.bare_device_generated",
                bare.RefreshToken == "rt-bare" && bare.DeviceId.Length == 32);

            // 指纹不泄露原文
            string fp = PikPakProtocol.Fingerprint("rt-secret-value");
            Check("pikpak.fingerprint.no_leak",
                !fp.Contains("secret") && fp.EndsWith("(15)", StringComparison.Ordinal), fp);

            // ── 粘贴识别 ──
            var pastePacked = PikPakPasteParser.Parse("ppw:rt-web|dev-web|sub1|ck0.cap");
            Check("pikpak.paste.packed",
                pastePacked.HasToken && pastePacked.WebClient
                && pastePacked.PackedCredential == "ppw:rt-web|dev-web|sub1|ck0.cap");
            var pasteWebJson = PikPakPasteParser.Parse(
                "{\"credentials_" + PikPakConstants.WebClientId
                + "\":{\"refresh_token\":\"rt-from-web\",\"sub\":\"sub9\"}}");
            Check("pikpak.paste.web_localstorage",
                pasteWebJson.HasToken && pasteWebJson.WebClient
                && pasteWebJson.RefreshToken == "rt-from-web"
                && pasteWebJson.Sub == "sub9"
                && pasteWebJson.PackedCredential.StartsWith("ppw:rt-from-web|",
                    StringComparison.Ordinal),
                pasteWebJson.PackedCredential);
            var pasteKv = PikPakPasteParser.Parse(
                "refresh_token=rt-kv-123456; device_id=devkv12345");
            Check("pikpak.paste.kv",
                pasteKv.HasToken && !pasteKv.WebClient
                && pasteKv.PackedCredential == "pprt:rt-kv-123456"
                && pasteKv.DeviceId == "devkv12345"
                && pasteKv.Warning.Length > 0);
            var pasteBare = PikPakPasteParser.Parse("rt-bare-token-1234567890");
            Check("pikpak.paste.bare",
                pasteBare.HasToken
                && pasteBare.PackedCredential == "pprt:rt-bare-token-1234567890");
            var pasteNone = PikPakPasteParser.Parse("随便一段没有令牌的话");
            Check("pikpak.paste.none",
                !pasteNone.HasToken && pasteNone.Warning.Contains("refresh_token"));
            Check("pikpak.paste.warning_no_leak",
                !pasteKv.Warning.Contains("rt-kv-123456"));

            // ── 分享链接 ──
            var share = PikPakShareLink.TryParse(
                "https://mypikpak.com/s/AbCd1234?pass_code=zz12");
            Check("pikpak.share.pass_code",
                share != null && share.Kind == PanKind.PikPak
                && share.ShareId == "AbCd1234" && share.Passcode == "zz12");
            var shareCn = PikPakShareLink.TryParse(
                "【文件】链接：https://mypikpak.com/s/XyZ98765 提取码：ab34");
            Check("pikpak.share.cn_text",
                shareCn != null && shareCn.ShareId == "XyZ98765"
                && shareCn.Passcode == "ab34");
            var shareBare = PikPakShareLink.TryParse("mypikpak.com/s/AbCd1234");
            Check("pikpak.share.bare_host",
                shareBare != null && shareBare.ShareId == "AbCd1234");
            Check("pikpak.share.evil_host",
                PikPakShareLink.TryParse("https://mypikpak.com.evil.com/s/AbCd1234") == null);
            Check("pikpak.share.not_pikpak",
                PikPakShareLink.TryParse("https://pan.quark.cn/s/AbCd1234") == null);

            // ── 下载头口径：只带 UA，剔除凭据头 ──
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Cookie", "fake" }, { "Authorization", "Bearer fake" },
                { "Referer", "https://mypikpak.com/" },
            };
            PikPakConstants.ApplyDownloadHeaders(headers);
            Check("pikpak.dlheaders.ua_only",
                headers["User-Agent"] == PikPakConstants.Ua
                && !headers.ContainsKey("Cookie")
                && !headers.ContainsKey("Authorization")
                && !headers.ContainsKey("Referer"));
            Check("pikpak.host_check",
                PikPakConstants.IsPikPakHost(new Uri("https://api-drive.mypikpak.com/x"))
                && !PikPakConstants.IsPikPakHost(new Uri("https://mypikpak.com.evil.com/x")));

            // ── 错误中文化 ──
            Check("pikpak.err.captcha",
                PikPakProtocol.ChineseError("captcha_required", 0, 400, "x")
                    .Contains("人机验证"));
            Check("pikpak.err.expired",
                PikPakProtocol.ChineseError("invalid_grant", 0, 400, "x")
                    .Contains("重新登录"));
            Check("pikpak.err.passcode",
                PikPakProtocol.ChineseError("pass_code_invalid", 0, 400, "x")
                    .Contains("提取码"));
            Check("pikpak.err.rate_limit",
                PikPakProtocol.ChineseError("", 0, 429, "x").Contains("限流"));
            Check("pikpak.err.unknown_keeps_code_only",
                PikPakProtocol.ChineseError("weird_code", 0, 400, "PikPak 请求失败")
                    == "PikPak 请求失败（错误码 weird_code）");

            // ── 登录态分类：网络/验证码不判失效，401/invalid_grant 才失效 ──
            Check("pikpak.classify.network",
                PikPakProtocol.ClassifyLoginFailure(
                    new System.Net.Http.HttpRequestException("boom")).Status
                    == PanLoginStatus.NetworkUnreachable);
            Check("pikpak.classify.captcha_not_expired",
                PikPakProtocol.ClassifyLoginFailure(
                    new QuarkApiException("PikPak 要求人机验证", "captcha_required"))
                    .Status == PanLoginStatus.Unknown);
            Check("pikpak.classify.invalid_grant",
                PikPakProtocol.ClassifyLoginFailure(
                    new QuarkApiException("PikPak 登录态已失效，请重新登录",
                        "invalid_grant", null, 400)).Status == PanLoginStatus.Expired);
            Check("pikpak.classify.5xx_not_expired",
                PikPakProtocol.ClassifyLoginFailure(
                    new QuarkApiException("PikPak 服务端暂时异常", null, null, 503))
                    .Status == PanLoginStatus.Unknown);

            // ── restore id 拆分 / 直链挑选 / 条目映射 ──
            List<string> fileIds, ancestorIds;
            PikPakProtocol.SplitRestoreIds(new List<PanFileEntry>
            {
                new PanFileEntry { Fid = "d1/d2/f3" },
                new PanFileEntry { Fid = "d1/f4" },
                new PanFileEntry { Fid = "f5" },
            }, out fileIds, out ancestorIds);
            Check("pikpak.restore.split",
                string.Join(",", fileIds) == "f3,f4,f5"
                && string.Join(",", ancestorIds) == "d1,d2",
                string.Join(",", fileIds) + "|" + string.Join(",", ancestorIds));

            object detail = PanJson.Deserialize(
                "{\"links\":{\"application/octet-stream\":{\"url\":\"https://cdn.example/f\"}},"
                + "\"web_content_link\":\"https://cdn.example/web\"}");
            Check("pikpak.link.pick_octet_stream",
                PikPakProtocol.PickDownloadUrl(detail) == "https://cdn.example/f");
            object detailWeb = PanJson.Deserialize(
                "{\"web_content_link\":\"https://cdn.example/web\"}");
            Check("pikpak.link.pick_web_fallback",
                PikPakProtocol.PickDownloadUrl(detailWeb) == "https://cdn.example/web");

            var mapped = PikPakProtocol.MapShareFiles(PanJson.Deserialize(
                "[{\"id\":\"d1\",\"name\":\"目录\",\"kind\":\"drive#folder\",\"size\":0},"
                + "{\"id\":\"f1\",\"name\":\"a.bin\",\"kind\":\"drive#file\",\"size\":123,"
                + "\"md5\":\"abc\"}]"), "root9");
            Check("pikpak.map.share",
                mapped.Count == 2 && mapped[0].IsDir && mapped[0].Fid == "root9/d1"
                && mapped[1].Size == 123 && mapped[1].Md5 == "abc");
        }

        private static void TestPikPakContract()
        {
            var recorded = new List<MockHttpServer.RecordedRequest>();
            {
                var client = new PikPakClient(
                    "pprt:rt-old-fake", "dev-fake-1234",
                    "https://api-drive.mypikpak.com", "https://user.mypikpak.com",
                    new PikPakFakeHandler(recorded));
                int credentialChanges = 0;
                client.CredentialChanged += () => credentialChanges++;
                try
                {
                    Check("pikpak.contract.kind_caps",
                        client.Kind == PanKind.PikPak && client.IsLoggedIn
                        && !client.Capabilities.TransferFree
                        && client.Capabilities.NeedsCaptcha
                        && client.DeviceId == "dev-fake-1234");

                    // 游客分享根目录（含分页）：不带 Authorization。
                    var shareRef = new PanShareRef
                    {
                        Kind = PanKind.PikPak, ShareId = "share1", Passcode = "zz12",
                    };
                    var root = client.ListShareAsync(shareRef, "0")
                        .GetAwaiter().GetResult();
                    Check("pikpak.contract.share_root_paged",
                        root.Count == 3 && root[0].IsDir && root[0].Fid == "d1"
                        && root[2].Fid == "f2",
                        "count=" + root.Count);
                    var guestReq = FindPikPakRequest(recorded, "/drive/v1/share?");
                    Check("pikpak.contract.share_guest_no_auth",
                        guestReq != null && guestReq.Header("Authorization") == null
                        && guestReq.Path.Contains("pass_code=zz12"));

                    // 子目录（需登录：续期轮换 + captcha + Bearer）。
                    var sub = client.ListShareAsync(shareRef, "d1")
                        .GetAwaiter().GetResult();
                    Check("pikpak.contract.share_subdir",
                        sub.Count == 1 && sub[0].Fid == "d1/f3" && sub[0].Size == 300);
                    Check("pikpak.contract.refresh_rotated",
                        client.CurrentRefreshToken == "pprt:rt-rotated-fake"
                        && credentialChanges >= 1,
                        client.CurrentRefreshToken);
                    var detailReq = FindPikPakRequest(recorded, "/drive/v1/share/detail");
                    Check("pikpak.contract.detail_auth_captcha",
                        detailReq != null
                        && detailReq.Header("Authorization") == "Bearer at-fake"
                        && detailReq.Header("X-Captcha-Token") == "ck0.cap-fake"
                        && detailReq.Path.Contains("parent_id=d1"));

                    // 校验登录态。
                    var validate = client.ValidateAsync().GetAwaiter().GetResult();
                    Check("pikpak.contract.validate",
                        validate.ok && validate.nick == "假昵称"
                        && client.AccountId == "sub-fake"
                        && client.LoginState.IsOk);

                    // 我的网盘 + 容量。
                    var own = client.ListOwnDirAsync("").GetAwaiter().GetResult();
                    Check("pikpak.contract.own_root",
                        own.Count == 1 && own[0].IsDir && own[0].Name == "GeZi");
                    var space = client.GetSpaceAsync().GetAwaiter().GetResult();
                    Check("pikpak.contract.space",
                        space.Total == 1000000 && space.Used == 12345);

                    // 分享转存取链：restore → 任务完成 → 副本直链，StoredId=临时目录。
                    var links = client.GetShareDownloadLinksAsync(shareRef,
                        new List<PanFileEntry>
                        {
                            new PanFileEntry
                            {
                                Fid = "d1/f3", Name = "nested.bin", Size = 300,
                            },
                        }).GetAwaiter().GetResult();
                    Check("pikpak.contract.share_links",
                        links.Count == 1
                        && links[0].DownloadUrl == "https://cdn.example/copy1"
                        && links[0].Fid == "d1/f3"
                        && links[0].StoredFileId == "copy1"
                        && links[0].StoredId == "temp1",
                        links.Count > 0 ? links[0].DownloadUrl : "none");
                    var restoreReq = FindPikPakRequest(recorded, "/drive/v1/share/restore");
                    Check("pikpak.contract.restore_body",
                        restoreReq != null
                        && restoreReq.Body.Contains("\"file_ids\":[\"f3\"]")
                        && restoreReq.Body.Contains("\"ancestor_ids\":[\"d1\"]")
                        && restoreReq.Body.Contains("\"parent_id\":\"temp1\""),
                        restoreReq == null ? "none" : restoreReq.Body);

                    // 自有文件直链 / 删除 / 清理临时目录。
                    var ownLinks = client.GetOwnDownloadLinksAsync(
                        new List<PanFileEntry>
                        {
                            new PanFileEntry { Fid = "copy1", Name = "nested.bin", Size = 300 },
                        }).GetAwaiter().GetResult();
                    Check("pikpak.contract.own_links",
                        ownLinks.Count == 1
                        && ownLinks[0].DownloadUrl == "https://cdn.example/copy1");
                    client.DeleteFilesAsync(new List<string> { "copy1" })
                        .GetAwaiter().GetResult();
                    client.CleanupStoredAsync(new List<string> { "temp1" })
                        .GetAwaiter().GetResult();
                    Check("pikpak.contract.delete_cleanup",
                        FindPikPakRequest(recorded, "/drive/v1/files:batchTrash") != null
                        && FindPikPakRequest(recorded, "DELETE:/drive/v1/files/temp1") != null);

                    // 探测：有效分享 Alive；需要提取码 Unknown（不误判失效）。
                    var probe = client.ProbeShareAsync(shareRef)
                        .GetAwaiter().GetResult();
                    Check("pikpak.contract.probe_alive",
                        probe.Status == ShareProbeStatus.Alive);
                    var probeNeedPass = client.ProbeShareAsync(new PanShareRef
                    {
                        Kind = PanKind.PikPak, ShareId = "needpass",
                    }).GetAwaiter().GetResult();
                    Check("pikpak.contract.probe_need_passcode_unknown",
                        probeNeedPass.Status == ShareProbeStatus.Unknown,
                        probeNeedPass.Reason);

                    // 账密登录（纯协议）：captcha/init → signin。
                    var login = PikPakClient.LoginAsync(
                        "user@example.com", "fake-password", "dev-login-1",
                        default, "https://user.mypikpak.com",
                        new PikPakFakeHandler(recorded)).GetAwaiter().GetResult();
                    Check("pikpak.contract.password_login",
                        login.refreshToken == "rt-login-fake" && login.sub == "sub-fake");
                    var signinReq = FindPikPakRequest(recorded, "/v1/auth/signin");
                    Check("pikpak.contract.signin_body",
                        signinReq != null
                        && signinReq.Body.Contains("\"grant_type\":\"password\"")
                        && signinReq.Body.Contains("\"captcha_token\":\"ck0.cap-fake\""));

                    // 账密错误：中文报错且不回显密码。
                    string loginError = "";
                    try
                    {
                        PikPakClient.LoginAsync(
                            "bad@example.com", "fake-password", "dev-login-1",
                            default, "https://user.mypikpak.com",
                            new PikPakFakeHandler(recorded)).GetAwaiter().GetResult();
                    }
                    catch (QuarkApiException ex)
                    {
                        loginError = ex.Message;
                    }
                    Check("pikpak.contract.password_login_chinese_error",
                        loginError.Contains("账号或密码")
                        && !loginError.Contains("fake-password"),
                        loginError);
                }
                finally
                {
                    client.Dispose();
                }
            }
        }

        private static MockHttpServer.RecordedRequest FindPikPakRequest(
            List<MockHttpServer.RecordedRequest> recorded, string pathMarker)
        {
            foreach (var req in recorded)
            {
                if (pathMarker.StartsWith("DELETE:", StringComparison.Ordinal))
                {
                    if (req.Method == "DELETE"
                        && req.Path.StartsWith(pathMarker.Substring(7),
                            StringComparison.Ordinal))
                        return req;
                }
                else if (req.Path.StartsWith(pathMarker, StringComparison.Ordinal))
                {
                    return req;
                }
            }
            return null;
        }

        private static MockHttpServer.MockResponse PikPakMockRespond(
            MockHttpServer.RecordedRequest req)
        {
            string path = req.Path ?? "";
            string body = req.Body ?? "";

            if (path.StartsWith("/v1/auth/token", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"access_token\":\"at-fake\",\"refresh_token\":\"rt-rotated-fake\","
                    + "\"expires_in\":3600,\"sub\":\"sub-fake\"}");
            if (path.StartsWith("/v1/shield/captcha/init", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"captcha_token\":\"ck0.cap-fake\"}");
            if (path.StartsWith("/v1/auth/signin", StringComparison.Ordinal))
            {
                if (body.Contains("bad@example.com"))
                    return new MockHttpServer.MockResponse(
                        "{\"error\":\"invalid_password\"}").WithStatus(400);
                return new MockHttpServer.MockResponse(
                    "{\"refresh_token\":\"rt-login-fake\",\"sub\":\"sub-fake\"}");
            }
            if (path.StartsWith("/v1/user/me", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"sub\":\"sub-fake\",\"name\":\"假昵称\","
                    + "\"picture\":\"https://cdn.example/avatar.png\"}");

            if (path.StartsWith("/drive/v1/share/detail", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"files\":[{\"id\":\"f3\",\"name\":\"nested.bin\","
                    + "\"kind\":\"drive#file\",\"size\":300}]}");
            if (path.StartsWith("/drive/v1/share/restore", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"restore_task_id\":\"task1\"}");
            if (path.StartsWith("/drive/v1/share?", StringComparison.Ordinal))
            {
                if (path.Contains("share_id=needpass"))
                    return new MockHttpServer.MockResponse("{\"files\":[]}");
                if (path.Contains("page_token=page2"))
                    return new MockHttpServer.MockResponse(
                        "{\"pass_code_token\":\"pct-fake\",\"files\":["
                        + "{\"id\":\"f2\",\"name\":\"b.bin\",\"kind\":\"drive#file\",\"size\":200}]}");
                return new MockHttpServer.MockResponse(
                    "{\"pass_code_token\":\"pct-fake\",\"next_page_token\":\"page2\","
                    + "\"files\":["
                    + "{\"id\":\"d1\",\"name\":\"目录\",\"kind\":\"drive#folder\",\"size\":0},"
                    + "{\"id\":\"f1\",\"name\":\"a.bin\",\"kind\":\"drive#file\",\"size\":100}]}");
            }
            if (path.StartsWith("/drive/v1/tasks/", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"phase\":\"PHASE_TYPE_COMPLETE\"}");
            if (path.StartsWith("/drive/v1/about", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"quota\":{\"limit\":1000000,\"usage\":12345}}");
            if (path.StartsWith("/drive/v1/files:batchTrash", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse("{}");
            if (req.Method == "DELETE"
                && path.StartsWith("/drive/v1/files/", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse("{}");
            if (req.Method == "POST"
                && path.StartsWith("/drive/v1/files", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"file\":{\"id\":\"temp1\"}}");
            if (path.StartsWith("/drive/v1/files/copy1", StringComparison.Ordinal))
                return new MockHttpServer.MockResponse(
                    "{\"id\":\"copy1\",\"name\":\"nested.bin\",\"size\":300,"
                    + "\"links\":{\"application/octet-stream\":"
                    + "{\"url\":\"https://cdn.example/copy1\"}}}");
            if (path.StartsWith("/drive/v1/files?", StringComparison.Ordinal))
            {
                if (path.Contains("parent_id=temp1"))
                    return new MockHttpServer.MockResponse(
                        "{\"files\":[{\"id\":\"copy1\",\"name\":\"nested.bin\","
                        + "\"kind\":\"drive#file\",\"size\":300}]}");
                return new MockHttpServer.MockResponse(
                    "{\"files\":[{\"id\":\"g1\",\"name\":\"GeZi\","
                    + "\"kind\":\"drive#folder\",\"size\":0}]}");
            }
            return new MockHttpServer.MockResponse(
                "{\"error\":\"not_found\"}").WithStatus(404);
        }
        /// <summary>进程内 fake handler：记录请求并按 PikPakMockRespond 回假响应（免 loopback）。</summary>
        private sealed class PikPakFakeHandler : HttpMessageHandler
        {
            private readonly List<MockHttpServer.RecordedRequest> _recorded;

            public PikPakFakeHandler(List<MockHttpServer.RecordedRequest> recorded)
            {
                _recorded = recorded;
            }

            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var recorded = new MockHttpServer.RecordedRequest
                {
                    Method = request.Method.Method,
                    Path = request.RequestUri.AbsolutePath + request.RequestUri.Query,
                    Body = request.Content == null
                        ? "" : await request.Content.ReadAsStringAsync(),
                };
                foreach (var header in request.Headers)
                    recorded.Headers[header.Key] = string.Join(",", header.Value);
                lock (_recorded)
                    _recorded.Add(recorded);
                var mock = PikPakMockRespond(recorded);
                return new HttpResponseMessage((HttpStatusCode)mock.StatusCode)
                {
                    Content = new StringContent(
                        mock.Body, Encoding.UTF8, "application/json"),
                };
            }

            protected override void Dispose(bool disposing)
            {
                // 记录列表由测试持有，handler 被客户端 Dispose 也不影响断言。
            }
        }

    }
}
