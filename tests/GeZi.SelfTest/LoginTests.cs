// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 内嵌登录离线自测：UC/阿里扫码解析、迅雷粘贴识别与自动续期、会话过期。
// 全部用假凭据与本地 mock，不发真实账号请求。

using System;
using System.IO;
using System.Text;
using GeZi.Core.Api;
using GeZi.Providers;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Qr;
using GeZi.Providers.Shared;
using GeZi.Providers.Xunlei;
using GeZi.Web;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static string B64(string s)
            => Convert.ToBase64String(Encoding.UTF8.GetBytes(s));

        private static string B64UrlNoPad(string s)
            => B64(s).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        private sealed class FakeSession : IDisposable
        {
            public bool Disposed;
            public void Dispose() { Disposed = true; }
        }

        private static void TestEmbeddedLogin()
        {
            // ── 阿里 passport 扫码解析 ──
            var gen = AliyunQrLoginService.ParseGenerate(
                "{\"content\":{\"data\":{\"t\":\"t-1\",\"ck\":\"ck-1\","
                + "\"codeContent\":\"https://example.com/qr\"}}}");
            Check("aliyun_qr.generate_ok",
                gen.Ok && gen.T == "t-1" && gen.Ck == "ck-1"
                && gen.CodeContent == "https://example.com/qr");
            Check("aliyun_qr.generate_bad",
                !AliyunQrLoginService.ParseGenerate("{\"content\":{\"data\":{}}}").Ok);
            Check("aliyun_qr.map_status",
                AliyunQrLoginService.MapStatus("NEW") == AliyunQrStage.WaitingScan
                && AliyunQrLoginService.MapStatus("SCANED") == AliyunQrStage.ScannedWaitConfirm
                && AliyunQrLoginService.MapStatus("EXPIRED") == AliyunQrStage.Expired
                && AliyunQrLoginService.MapStatus("CONFIRMED") == AliyunQrStage.Confirmed);

            string bizCamel = B64("{\"pds_login_result\":{\"accessToken\":\"at-1\","
                + "\"refreshToken\":\"rt-1\"}}");
            var poll = AliyunQrLoginService.ParsePoll(
                "{\"content\":{\"data\":{\"qrCodeStatus\":\"CONFIRMED\",\"bizExt\":\""
                + bizCamel + "\"}}}");
            Check("aliyun_qr.poll_confirmed_camel",
                poll.Stage == AliyunQrStage.Confirmed
                && poll.AccessToken == "at-1" && poll.RefreshToken == "rt-1");

            // snake_case + pds_login_result 为 JSON 字符串 + base64url 无填充
            string inner = "{\"access_token\":\"at-2\",\"refresh_token\":\"rt-2\"}";
            string bizSnake = B64UrlNoPad("{\"pds_login_result\":"
                + System.Text.Json.JsonSerializer.Serialize(inner) + "}");
            var (at2, rt2) = AliyunQrLoginService.ParseBizExt(bizSnake);
            Check("aliyun_qr.biz_ext_snake_string", at2 == "at-2" && rt2 == "rt-2");

            Check("aliyun_qr.poll_waiting",
                AliyunQrLoginService.ParsePoll(
                    "{\"content\":{\"data\":{\"qrCodeStatus\":\"NEW\"}}}")
                    .Stage == AliyunQrStage.WaitingScan);
            Check("aliyun_qr.poll_scanned",
                AliyunQrLoginService.ParsePoll(
                    "{\"content\":{\"data\":{\"qrCodeStatus\":\"SCANED\"}}}")
                    .Stage == AliyunQrStage.ScannedWaitConfirm);
            // 已确认却解析不出 token：不能伪装登录成功
            var noToken = AliyunQrLoginService.ParsePoll(
                "{\"content\":{\"data\":{\"qrCodeStatus\":\"CONFIRMED\",\"bizExt\":\""
                + B64("{}") + "\"}}}");
            Check("aliyun_qr.confirmed_no_token_not_success",
                noToken.Stage == AliyunQrStage.Expired && noToken.Message.Length > 0);
            Check("aliyun_qr.biz_ext_garbage",
                AliyunQrLoginService.ParseBizExt("!!!not-base64!!!").accessToken == "");

            // 阿里扫码服务对本地 mock 的请求形态（generate GET / query POST 表单 t+ck）
            using (var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                if (path.IndexOf("generate.do", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"content\":{\"data\":{\"t\":\"mt\",\"ck\":\"mck\","
                        + "\"codeContent\":\"https://example.com/m\"}}}");
                if (path.IndexOf("query.do", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"content\":{\"data\":{\"qrCodeStatus\":\"CONFIRMED\",\"bizExt\":\""
                        + bizCamel + "\"}}}");
                return new MockHttpServer.MockResponse("{}");
            }))
            using (var svc = new AliyunQrLoginService(server.BaseUrl))
            {
                var qr = svc.GenerateAsync().GetAwaiter().GetResult();
                var p = svc.PollOnceAsync(qr.T, qr.Ck).GetAwaiter().GetResult();
                var reqs = server.Requests;
                Check("aliyun_qr.mock_flow",
                    qr.Ok && p.Stage == AliyunQrStage.Confirmed && p.RefreshToken == "rt-1");
                Check("aliyun_qr.mock_request_shape",
                    reqs.Count == 2
                    && reqs[0].Path.IndexOf("appName=aliyun_drive", StringComparison.Ordinal) >= 0
                    && reqs[1].Method == "POST"
                    && (reqs[1].Body ?? "").IndexOf("t=mt", StringComparison.Ordinal) >= 0
                    && (reqs[1].Body ?? "").IndexOf("ck=mck", StringComparison.Ordinal) >= 0);
            }

            // ── UC / 夸克 CAS 扫码 ──
            string ucUrl = LoginQrService.BuildScanUrl(PanKind.Uc, "tok en");
            Check("uc_qr.scan_url",
                ucUrl.StartsWith("https://su.uc.cn/1_n0ZCv?", StringComparison.Ordinal)
                && ucUrl.IndexOf("client_id=381", StringComparison.Ordinal) >= 0
                && ucUrl.IndexOf("token=tok%20en", StringComparison.Ordinal) >= 0
                && ucUrl.IndexOf("uc_biz_str=S%3Acustom%7CC%3Atitlebar_fix",
                    StringComparison.Ordinal) >= 0);
            string quarkUrl = LoginQrService.BuildScanUrl(PanKind.Quark, "tok");
            Check("quark_qr.scan_url_unchanged",
                quarkUrl.IndexOf("client_id=532", StringComparison.Ordinal) >= 0
                && quarkUrl.IndexOf("token=tok", StringComparison.Ordinal) >= 0);
            Check("cas_qr.map_status",
                LoginQrService.MapPollStatus(50004001, "") == QrLoginStage.WaitingScan
                && LoginQrService.MapPollStatus(50004002, "") == QrLoginStage.Expired
                && LoginQrService.MapPollStatus(50004003, "") == QrLoginStage.Expired
                && LoginQrService.MapPollStatus(2000000, "ticket-1") == QrLoginStage.GotTicket
                && LoginQrService.MapPollStatus(12345, "") == QrLoginStage.ScannedWaitConfirm);
            var cas = LoginQrService.ParseCasResponse(
                "{\"status\":2000000,\"message\":\"ok\",\"data\":{\"members\":"
                + "{\"token\":\"tk-1\",\"service_ticket\":\"st-1\"}}}", out string casToken);
            Check("cas_qr.parse_response",
                casToken == "tk-1" && cas.Ticket == "st-1"
                && cas.Stage == QrLoginStage.GotTicket);

            // ── 粘贴自动识别 ──
            var paste = LoginPasteParser.ParseXunleiPaste(
                "pan_token=abc.def.ghi; deviceid=div101.0123456789abcdef0123456789abcdef; "
                + "x-captcha-token=cap-1");
            Check("paste.xunlei_cookie_string",
                paste.PanToken == "abc.def.ghi"
                && paste.DeviceId == "div101.0123456789abcdef0123456789abcdef"
                && paste.CaptchaToken == "cap-1");
            string jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.signaturepart";
            Check("paste.xunlei_bearer",
                LoginPasteParser.ParseXunleiPaste("Authorization: Bearer " + jwt)
                    .PanToken == jwt);
            Check("paste.xunlei_bare_jwt",
                LoginPasteParser.ParseXunleiPaste(jwt).PanToken == jwt);
            Check("paste.xunlei_nothing",
                !LoginPasteParser.ParseXunleiPaste("hello world").HasPanToken);

            Check("paste.uc_cookie_complete",
                LoginPasteParser.CheckQuarkUcCookie("__pus=a; __puus=b", "UC 网盘").Complete);
            var missPus = LoginPasteParser.CheckQuarkUcCookie("__puus=b", "UC 网盘");
            Check("paste.uc_cookie_missing_pus",
                !missPus.Complete && missPus.HasPuus && missPus.Warning.IndexOf("__pus") >= 0);
            var missPuus = LoginPasteParser.CheckQuarkUcCookie("__pus=a", "UC 网盘");
            Check("paste.uc_cookie_missing_puus",
                !missPuus.HasPuus && missPuus.Warning.IndexOf("__puus") >= 0);

            // ── 登录会话过期清理 ──
            var now = DateTimeOffset.UtcNow;
            var store = new ExpiringSessionStore<FakeSession>(() => now);
            var sess = new FakeSession();
            store.Put("s1", sess, TimeSpan.FromMinutes(5));
            Check("session.alive_before_ttl", store.TryGet("s1", out var got) && got == sess);
            now = now.AddMinutes(6);
            Check("session.expired_removed_and_disposed",
                !store.TryGet("s1", out _) && sess.Disposed && store.Count == 0);
            var sess2 = new FakeSession();
            store.Put("s2", sess2, TimeSpan.FromMinutes(1));
            now = now.AddMinutes(2);
            Check("session.sweep", store.Sweep() == 1 && sess2.Disposed);

            // ── 迅雷 refresh_token 凭据模型与落盘加密 ──
            var cred = new PanCredential { PanToken = "pt-old", XunleiRefreshToken = "xrt-old" };
            var changed = cred.MergeNonEmptyFrom(new PanCredential
            {
                PanToken = "pt-new",
                XunleiRefreshToken = "xrt-new",
            });
            Check("xunlei_cred.merge_refresh",
                changed.Contains("XunleiRefreshToken") && cred.XunleiRefreshToken == "xrt-new"
                && cred.Clone().XunleiRefreshToken == "xrt-new");

            string dir = Path.Combine(_tmp, "state-xunlei-login");
            var state = new GeZiState(dir);
            var rec = state.UpsertAccount(PanKind.Xunlei, null, "迅雷测试",
                new PanCredential
                {
                    PanToken = "pt-secret-1",
                    XunleiRefreshToken = "xrt-secret-1",
                    DeviceId = "dev-1",
                });
            string raw = File.ReadAllText(Path.Combine(dir, "gezi.state.json"));
            Check("xunlei_cred.encrypted_at_rest",
                !raw.Contains("pt-secret-1") && !raw.Contains("xrt-secret-1"));
            Check("xunlei_cred.persisted",
                new GeZiState(dir).FindAccount(rec.Id).ToCredential()
                    .XunleiRefreshToken == "xrt-secret-1");

            // ── 迅雷安全验证识别 ──
            Check("xunlei_verify.review_panel",
                XunleiLoginService.IsVerificationRequired(
                    PanJson.Deserialize("{\"error\":\"review_panel\"}")));
            Check("xunlei_verify.code_1007",
                XunleiLoginService.IsVerificationRequired(
                    PanJson.Deserialize("{\"errorCode\":\"1007\"}")));
            Check("xunlei_verify.normal_not_flagged",
                !XunleiLoginService.IsVerificationRequired(
                    PanJson.Deserialize("{\"errorCode\":\"0\",\"sessionID\":\"s\"}")));

            // ── 迅雷自动续期（mock auth + about） ──
            string expiredJwt = B64UrlNoPad("{\"alg\":\"none\"}") + "."
                + B64UrlNoPad("{\"sub\":\"u1\",\"aud\":\"" + XunleiConstants.AppClientId
                    + "\",\"exp\":1000000000}") + ".sig";
            bool credentialChanged = false;
            using (var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                if (path.IndexOf("/v1/auth/token", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"access_token\":\"pt-refreshed\",\"refresh_token\":\"xrt-rotated\"}");
                if (path.IndexOf("/drive/v1/about", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse("{\"name\":\"迅雷用户甲\"}");
                return new MockHttpServer.MockResponse("{}");
            }))
            using (var client = new XunleiClient(expiredJwt, "", server.BaseUrl,
                       "0123456789abcdef0123456789abcdef", server.BaseUrl, "xrt-old"))
            {
                client.CredentialChanged += () => credentialChanged = true;
                var (ok, nick) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("xunlei_refresh.validate_after_refresh", ok && nick == "迅雷用户甲");
                Check("xunlei_refresh.tokens_rotated",
                    client.PanToken == "pt-refreshed"
                    && client.RefreshToken == "xrt-rotated"
                    && credentialChanged);
                var snapshot = CredentialSnapshot.FromProvider(client);
                Check("xunlei_refresh.snapshot_writeback",
                    snapshot.PanToken == "pt-refreshed"
                    && snapshot.XunleiRefreshToken == "xrt-rotated");
            }
        }
    }
}
