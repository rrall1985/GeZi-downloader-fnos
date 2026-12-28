// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 天翼云盘离线自测：粘贴识别、分享链接解析、下载请求头、登录分类，
// 以及对本地 mock 的完整契约流程（校验/容量/自有目录/分享解析含访问码/
// 转存取链/清理/删除/旧临时目录清理/错误口径）。
// 全部用假凭据与本地 mock，不发真实账号请求。
//
// ⚠️ 注册方式（协调者整合时在 Program.cs 的 Run 列表里加一行）：
//     Run("tianyi", TestTianyi);
// 前置条件：PanKind 已新增 Tianyi 枚举成员（建议与上游一致取 6）。

using System;
using System.Collections.Generic;
using GeZi.Core.Api;
using GeZi.Providers.Shared;
using GeZi.Providers.Tianyi;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private const string TianyiFakeCookie =
            "COOKIE_LOGIN_USER=fake-login-user; LOGIN_USER=fake-user; JSESSIONID=fake-session";

        private static void TestTianyi()
        {
            TestTianyiPaste();
            TestTianyiShareUrlParse();
            TestTianyiHeadersAndClassifier();
            TestTianyiMockFlow();
            TestTianyiMockErrors();
        }

        private static void TestTianyiPaste()
        {
            var plain = TianyiLoginPaste.Parse(TianyiFakeCookie);
            Check("tianyi_paste.plain_cookie",
                plain.HasLoginCookie
                && plain.Cookie.IndexOf("COOKIE_LOGIN_USER=fake-login-user", StringComparison.Ordinal) >= 0
                && plain.Warning == "");

            var header = TianyiLoginPaste.Parse("Cookie: " + TianyiFakeCookie);
            Check("tianyi_paste.cookie_header", header.HasLoginCookie);

            var curl = TianyiLoginPaste.Parse(
                "curl 'https://cloud.189.cn/api/open/user/getUserInfoForPortal.action' "
                + "-H 'Cookie: " + TianyiFakeCookie + "' -H 'Accept: application/json'");
            Check("tianyi_paste.curl", curl.HasLoginCookie
                && curl.Cookie.IndexOf("Accept", StringComparison.Ordinal) < 0);

            var setCookie = TianyiLoginPaste.Parse(
                "Set-Cookie: COOKIE_LOGIN_USER=abc=def; Domain=.189.cn; Path=/; HttpOnly\n"
                + "Set-Cookie: JSESSIONID=js1; Domain=cloud.189.cn; Path=/");
            Check("tianyi_paste.set_cookie_attrs_dropped",
                setCookie.HasLoginCookie
                && setCookie.Cookie.IndexOf("COOKIE_LOGIN_USER=abc=def", StringComparison.Ordinal) >= 0
                && setCookie.Cookie.IndexOf("Domain", StringComparison.OrdinalIgnoreCase) < 0
                && setCookie.Cookie.IndexOf("HttpOnly", StringComparison.OrdinalIgnoreCase) < 0);

            // 分享访问码 Cookie 不是登录态，必须剔除；空值不能覆盖已有非空值。
            var shareOnly = TianyiLoginPaste.Parse(
                "share_SID1=9x8y; COOKIE_LOGIN_USER=real; COOKIE_LOGIN_USER=");
            Check("tianyi_paste.share_cookie_dropped_empty_not_override",
                shareOnly.HasLoginCookie
                && shareOnly.Cookie.IndexOf("share_", StringComparison.Ordinal) < 0
                && shareOnly.Cookie.IndexOf("COOKIE_LOGIN_USER=real", StringComparison.Ordinal) >= 0);

            var missing = TianyiLoginPaste.Parse("JSESSIONID=only-session; foo=bar");
            Check("tianyi_paste.missing_login_cookie",
                !missing.HasLoginCookie && missing.Cookie == ""
                && missing.Warning.IndexOf("COOKIE_LOGIN_USER", StringComparison.Ordinal) >= 0);

            var empty = TianyiLoginPaste.Parse("   ");
            Check("tianyi_paste.empty", !empty.HasLoginCookie && empty.Warning.Length > 0);

            Check("tianyi_paste.has_login_cookie",
                TianyiLoginPaste.HasLoginCookie("LOGIN_USER=x")
                && !TianyiLoginPaste.HasLoginCookie("COOKIE_LOGIN_USER=; JSESSIONID=y")
                && !TianyiLoginPaste.HasLoginCookie(""));
        }

        private static void TestTianyiShareUrlParse()
        {
            var byCode = TianyiShareUrlParser.TryParse(
                "https://cloud.189.cn/web/share?code=ABC123&accessCode=9x8y");
            Check("tianyi_parse.code_and_access_code",
                byCode != null && byCode.Kind == PanKind.Tianyi
                && byCode.ShareId == "ABC123" && byCode.Passcode == "9x8y");

            var byPath = TianyiShareUrlParser.TryParse("https://cloud.189.cn/t/XYZ789");
            Check("tianyi_parse.t_path",
                byPath != null && byPath.ShareId == "XYZ789" && byPath.Passcode == "");

            var byHash = TianyiShareUrlParser.TryParse(
                "分享链接：https://h5.cloud.189.cn/share.html#/t/HASH42 访问码：ab12");
            Check("tianyi_parse.hash_and_cn_passcode",
                byHash != null && byHash.ShareId == "HASH42" && byHash.Passcode == "ab12");

            var bare = TianyiShareUrlParser.TryParse("cloud.189.cn/web/share?code=BARE01");
            Check("tianyi_parse.bare_host", bare != null && bare.ShareId == "BARE01");

            Check("tianyi_parse.evil_host_reject",
                TianyiShareUrlParser.TryParse(
                    "https://cloud.189.cn.evil.com/web/share?code=ABC123") == null
                && TianyiShareUrlParser.TryParse("https://pan.quark.cn/s/abcdef") == null
                && TianyiShareUrlParser.TryParse("没有链接") == null);
        }

        private static void TestTianyiHeadersAndClassifier()
        {
            var headers = TianyiConstants.BuildDownloadHeaders();
            Check("tianyi_headers.download_no_cookie",
                !headers.ContainsKey("Cookie")
                && headers["User-Agent"] == TianyiConstants.UserAgent
                && headers["Referer"] == "https://cloud.189.cn/web/"
                && headers["Origin"] == "https://cloud.189.cn");

            using (var anon = new TianyiClient(""))
            {
                Check("tianyi_client.anon",
                    anon.Kind == PanKind.Tianyi && !anon.IsLoggedIn
                    && anon.DisplayName == "天翼云盘"
                    && !anon.Capabilities.TransferFree
                    && anon.Capabilities.SupportsPasscode
                    && anon.Capabilities.SupportsSubFolder
                    && anon.Capabilities.RequiresLogin);
                var (ok, _) = anon.ValidateAsync().GetAwaiter().GetResult();
                Check("tianyi_client.anon_validate",
                    !ok && anon.LoginState.Status == PanLoginStatus.Expired);
                bool threw = false;
                try { anon.ListOwnDirAsync("0").GetAwaiter().GetResult(); }
                catch (QuarkApiException ex)
                {
                    threw = ex.Message.IndexOf("未登录", StringComparison.Ordinal) >= 0;
                }
                Check("tianyi_client.anon_list_own_guard", threw);
            }

            Check("tianyi_classifier.expired_codes",
                TianyiLoginClassifier.FromException(new QuarkApiException(
                    "session invalid", "InvalidSessionKey", null, 200)).Status
                    == PanLoginStatus.Expired
                && TianyiLoginClassifier.FromException(new QuarkApiException(
                    "unauthorized", null, null, 401)).Status == PanLoginStatus.Expired
                && TianyiLoginClassifier.FromException(new QuarkApiException(
                    "redirect", "InvalidSessionKey", null, 302)).Status
                    == PanLoginStatus.Expired);
            Check("tianyi_classifier.transient_not_expired",
                TianyiLoginClassifier.FromException(new QuarkApiException(
                    "boom", null, null, 502)).Status == PanLoginStatus.Unknown
                && TianyiLoginClassifier.FromException(
                    new System.Net.Http.HttpRequestException("connection refused")).Status
                    == PanLoginStatus.NetworkUnreachable);
        }

        private static void TestTianyiMockFlow()
        {
            using (var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                if (path.IndexOf("getUserInfoForPortal", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"res_code\":0,\"nickName\":\"小翼\",\"userId\":12345}")
                        .WithHeader("Set-Cookie",
                            "COOKIE_LOGIN_USER=rotated-user; Domain=.189.cn; Path=/")
                        .WithHeader("Set-Cookie",
                            "JSESSIONID=evil-session; Domain=evil.com; Path=/");
                if (path.IndexOf("getUserSizeInfo", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"cloudCapacityInfo\":{\"totalSize\":1000,\"usedSize\":250}}");
                if (path.IndexOf("listFiles", StringComparison.Ordinal) >= 0)
                {
                    if (path.IndexOf("folderId=-11", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"fileListAO\":{\"count\":3,"
                            + "\"folderList\":[{\"id\":\"900\",\"name\":\"GeZi\"},"
                            + "{\"id\":\"901\",\"name\":\"GeZi临时转存_old\"}],"
                            + "\"fileList\":[{\"id\":\"902\",\"name\":\"readme.txt\",\"size\":10}]}}");
                    if (path.IndexOf("folderId=temp123", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"fileListAO\":{\"count\":1,\"folderList\":[],"
                            + "\"fileList\":[{\"id\":\"copy1\",\"name\":\"a.txt\",\"size\":100}]}}");
                    return new MockHttpServer.MockResponse(
                        "{\"fileListAO\":{\"count\":0,\"folderList\":[],\"fileList\":[]}}");
                }
                if (path.IndexOf("createFolder", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse("{\"id\":\"temp123\"}");
                if (path.IndexOf("getShareInfoByCodeV2", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"shareId\":\"SID1\",\"fileId\":\"root1\",\"isFolder\":true,"
                        + "\"shareMode\":\"1\",\"needAccessCode\":true,\"shareType\":3}");
                if (path.IndexOf("checkAccessCode", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse("\"SID1\"");
                if (path.IndexOf("listShareDir", StringComparison.Ordinal) >= 0)
                {
                    if (path.IndexOf("fileId=sub1", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"fileListAO\":{\"count\":1,\"folderList\":[],"
                            + "\"fileList\":[{\"id\":\"f2\",\"name\":\"b.txt\",\"size\":200}]}}");
                    return new MockHttpServer.MockResponse(
                        "{\"fileListAO\":{\"count\":2,"
                        + "\"folderList\":[{\"id\":\"sub1\",\"name\":\"子目录\"}],"
                        + "\"fileList\":[{\"id\":\"f1\",\"name\":\"a.txt\",\"size\":100,"
                        + "\"md5\":\"abc123\"}]}}");
                }
                if (path.IndexOf("createBatchTask", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse("{\"taskId\":\"task1\"}");
                if (path.IndexOf("checkBatchTask", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"taskStatus\":4,\"successedCount\":1,\"failedCount\":0}");
                if (path.IndexOf("getFileDownloadUrl", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"fileDownloadUrl\":\"http://download.cloud.189.cn/file/a.txt"
                        + "?sig=xyz&amp;exp=1\"}");
                return new MockHttpServer.MockResponse(
                    "{\"res_code\":\"UnknownPath\",\"res_message\":\"mock 未覆盖: " + path + "\"}");
            }))
            using (var client = new TianyiClient(TianyiFakeCookie, server.BaseUrl + "/api", 1))
            {
                bool credentialChanged = false;
                client.CredentialChanged += () => credentialChanged = true;

                var (ok, nick) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("tianyi_mock.validate",
                    ok && nick == "小翼" && client.AccountId == "12345"
                    && client.LoginState.IsOk && client.LastError == "");
                Check("tianyi_mock.cookie_rotation",
                    credentialChanged
                    && client.CookieStr.IndexOf(
                        "COOKIE_LOGIN_USER=rotated-user", StringComparison.Ordinal) >= 0
                    && client.CookieStr.IndexOf(
                        "JSESSIONID=fake-session", StringComparison.Ordinal) >= 0
                    && client.CookieStr.IndexOf("evil-session", StringComparison.Ordinal) < 0);

                var space = client.GetSpaceAsync().GetAwaiter().GetResult();
                Check("tianyi_mock.space", space.Total == 1000 && space.Used == 250);

                var own = client.ListOwnDirAsync("0").GetAwaiter().GetResult();
                Check("tianyi_mock.list_own_root",
                    own.Count == 3 && own[0].IsDir && own[0].Name == "GeZi"
                    && own[2].Fid == "902" && own[2].Size == 10);

                var shareRef = new PanShareRef
                {
                    Kind = PanKind.Tianyi, ShareId = "ABC123", Passcode = "9x8y",
                };
                var shareRoot = client.ListShareAsync(shareRef, "0").GetAwaiter().GetResult();
                Check("tianyi_mock.list_share_root",
                    shareRoot.Count == 2 && shareRoot[0].IsDir && shareRoot[0].Fid == "sub1"
                    && shareRoot[1].Fid == "f1" && shareRoot[1].Md5 == "abc123");
                var shareSub = client.ListShareAsync(shareRef, "sub1").GetAwaiter().GetResult();
                Check("tianyi_mock.list_share_subdir",
                    shareSub.Count == 1 && shareSub[0].Fid == "f2");

                var probe = client.ProbeShareAsync(shareRef).GetAwaiter().GetResult();
                Check("tianyi_mock.probe_alive", probe.IsAlive);

                var files = new List<PanFileEntry>
                {
                    new PanFileEntry
                    {
                        Fid = "f1", Name = "a.txt", Size = 100, IsDir = false, Md5 = "abc123",
                    },
                };
                var links = client.GetShareDownloadLinksAsync(shareRef, files)
                    .GetAwaiter().GetResult();
                Check("tianyi_mock.share_transfer_link",
                    links.Count == 1
                    && links[0].Fid == "f1"
                    && links[0].StoredFileId == "copy1"
                    && links[0].StoredId == "temp123"
                    && links[0].DownloadUrl
                        == "https://download.cloud.189.cn/file/a.txt?sig=xyz&exp=1");

                client.CleanupStoredAsync(new List<string> { links[0].StoredId })
                    .GetAwaiter().GetResult();
                client.DeleteFilesAsync(new List<string> { "copy1" }).GetAwaiter().GetResult();
                int purged = client.PurgeLegacyTempFoldersAsync().GetAwaiter().GetResult();
                Check("tianyi_mock.purge_legacy", purged == 1);

                // 请求形态断言：路径/头/表单/分享 Cookie。
                var reqs = server.Requests;
                bool sawShareCookie = false, sawSave = false, sawCleanup = false,
                    sawDelete = false, sawPurge = false, sawSignType = false;
                foreach (var r in reqs)
                {
                    string p = r.Path ?? "";
                    string b = Uri.UnescapeDataString(r.Body ?? "");
                    string cookie = r.Header("Cookie") ?? "";
                    if (p.IndexOf("listShareDir", StringComparison.Ordinal) >= 0
                        && cookie.IndexOf("share_SID1=9x8y", StringComparison.Ordinal) >= 0
                        && p.IndexOf("accessCode=9x8y", StringComparison.Ordinal) >= 0)
                        sawShareCookie = true;
                    if (r.Header("Sign-Type") == "1")
                        sawSignType = true;
                    if (b.IndexOf("type=SHARE_SAVE", StringComparison.Ordinal) >= 0
                        && b.IndexOf("targetFolderId=temp123", StringComparison.Ordinal) >= 0
                        && b.IndexOf("shareId=SID1", StringComparison.Ordinal) >= 0
                        && b.IndexOf("\"fileId\":\"f1\"", StringComparison.Ordinal) >= 0)
                        sawSave = true;
                    if (b.IndexOf("type=DELETE", StringComparison.Ordinal) >= 0
                        && b.IndexOf("\"fileId\":\"temp123\"", StringComparison.Ordinal) >= 0
                        && b.IndexOf("\"isFolder\":1", StringComparison.Ordinal) >= 0)
                        sawCleanup = true;
                    if (b.IndexOf("type=DELETE", StringComparison.Ordinal) >= 0
                        && b.IndexOf("\"fileId\":\"copy1\"", StringComparison.Ordinal) >= 0
                        && b.IndexOf("\"isFolder\":0", StringComparison.Ordinal) >= 0)
                        sawDelete = true;
                    if (b.IndexOf("type=DELETE", StringComparison.Ordinal) >= 0
                        && b.IndexOf("\"fileId\":\"901\"", StringComparison.Ordinal) >= 0)
                        sawPurge = true;
                }
                Check("tianyi_mock.request_shape",
                    sawShareCookie && sawSave && sawCleanup && sawDelete && sawPurge
                    && sawSignType);
            }
        }

        private static void TestTianyiMockErrors()
        {
            // 非 JSON（502 网页）：带状态码的中文提示，不判登录失效。
            using (var server = new MockHttpServer(req =>
                new MockHttpServer.MockResponse("<html><body>bad gateway</body></html>")
                    .WithStatus(502)))
            using (var client = new TianyiClient(TianyiFakeCookie, server.BaseUrl + "/api", 1))
            {
                var (ok, _) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("tianyi_err.non_json_validate",
                    !ok && client.LoginState.Status == PanLoginStatus.Unknown
                    && client.LastError.IndexOf("HTTP 502", StringComparison.Ordinal) >= 0);
                QuarkApiException caught = null;
                try { client.ListOwnDirAsync("0").GetAwaiter().GetResult(); }
                catch (QuarkApiException ex) { caught = ex; }
                Check("tianyi_err.non_json_status_code",
                    caught != null && caught.HttpStatus == 502
                    && caught.Message.IndexOf("疑似网页", StringComparison.Ordinal) >= 0
                    && caught.Message.IndexOf("bad gateway", StringComparison.Ordinal) < 0);
            }

            // 3xx = 会话过期（不跟跳）。
            using (var server = new MockHttpServer(req =>
                new MockHttpServer.MockResponse("<html>login</html>").WithStatus(302)
                    .WithHeader("Location", "https://cloud.189.cn/web/")))
            using (var client = new TianyiClient(TianyiFakeCookie, server.BaseUrl + "/api", 1))
            {
                var (ok, _) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("tianyi_err.redirect_expired",
                    !ok && client.LoginState.Status == PanLoginStatus.Expired
                    && client.LastError.IndexOf("会话已过期", StringComparison.Ordinal) >= 0);
            }

            // check ip error：中文说明 + 按需重登处理。
            using (var server = new MockHttpServer(req =>
                new MockHttpServer.MockResponse(
                    "{\"res_code\":\"-1\",\"res_message\":\"check ip error\"}")))
            using (var client = new TianyiClient(TianyiFakeCookie, server.BaseUrl + "/api", 1))
            {
                var (ok, _) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("tianyi_err.check_ip",
                    !ok && client.LoginState.Status == PanLoginStatus.Expired
                    && client.LastError.IndexOf("登录 IP", StringComparison.Ordinal) >= 0);
            }

            // 分享失效 / 访问码错 / 缺访问码。
            using (var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                if (path.IndexOf("getShareInfoByCodeV2", StringComparison.Ordinal) >= 0)
                {
                    if (path.IndexOf("shareCode=GONE01", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"res_code\":\"ShareCanceled\","
                            + "\"res_message\":\"share canceled\"}");
                    return new MockHttpServer.MockResponse(
                        "{\"shareId\":\"SID2\",\"fileId\":\"root2\",\"isFolder\":true,"
                        + "\"needAccessCode\":true,\"shareType\":3}");
                }
                if (path.IndexOf("checkAccessCode", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"res_code\":\"ShareAccessCodeNotMatch\","
                        + "\"res_message\":\"access code error\"}");
                return new MockHttpServer.MockResponse("{}");
            }))
            using (var client = new TianyiClient(TianyiFakeCookie, server.BaseUrl + "/api", 1))
            {
                var gone = client.ProbeShareAsync(new PanShareRef
                {
                    Kind = PanKind.Tianyi, ShareId = "GONE01",
                }).GetAwaiter().GetResult();
                Check("tianyi_err.probe_invalid", gone.IsInvalid);

                var noCode = new PanShareRef { Kind = PanKind.Tianyi, ShareId = "NEED01" };
                bool passcodeRequired = false;
                try { client.ListShareAsync(noCode, "0").GetAwaiter().GetResult(); }
                catch (PasscodeRequiredException) { passcodeRequired = true; }
                Check("tianyi_err.passcode_required", passcodeRequired);

                var probeNoCode = client.ProbeShareAsync(noCode).GetAwaiter().GetResult();
                Check("tianyi_err.probe_no_code_unknown",
                    probeNoCode.Status == ShareProbeStatus.Unknown);

                var wrong = new PanShareRef
                {
                    Kind = PanKind.Tianyi, ShareId = "NEED01", Passcode = "wrong1",
                };
                QuarkApiException caught = null;
                try { client.ListShareAsync(wrong, "0").GetAwaiter().GetResult(); }
                catch (QuarkApiException ex) { caught = ex; }
                Check("tianyi_err.wrong_access_code",
                    caught != null
                    && caught.Message.IndexOf("访问码不正确", StringComparison.Ordinal) >= 0);
                var probeWrong = client.ProbeShareAsync(wrong).GetAwaiter().GetResult();
                Check("tianyi_err.probe_wrong_code_unknown",
                    probeWrong.Status == ShareProbeStatus.Unknown);
            }
        }
    }
}
