// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 115 网盘 Provider 离线自测：分享链接/粘贴登录识别、加密形态、
// 错误翻译，以及对本地 MockHttpServer 的契约测试（列分享分页、
// 转存取链、容量不足降级免转存、自有盘取链、删除确认、容量、
// 探测三态、Set-Cookie 续期）。全部假凭据，不发真实账号请求。
//
// 注册方式（协调者整合时在 Program.cs 加一行）：
//     Run("pan115", TestPan115);
// 前置条件：GeZi.Core.Api.PanKind 新增 Pan115 = 5。

using System;
using System.Collections.Generic;
using System.Text;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.Pan115;
using GeZi.Providers.Shared;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private const string Fake115Cookie =
            "UID=12345_1700000000_fakeuidsig; CID=fakecid; SEID=fakeseid";

        private static void TestPan115()
        {
            TestPan115ShareLink();
            TestPan115LoginPaste();
            TestPan115SessionAndHeaders();
            TestPan115CryptoAndErrors();
            TestPan115MockFlow();
        }

        // ── 分享链接识别 ──────────────────────────────────────────
        private static void TestPan115ShareLink()
        {
            var r = Pan115ShareLink.Parse("https://115.com/s/swabcd1234?password=abcd");
            Check("pan115.parse.basic",
                r != null && r.Kind == PanKind.Pan115
                && r.ShareId == "swabcd1234" && r.Passcode == "abcd");

            r = Pan115ShareLink.Parse("https://115cdn.com/s/swxyz98765");
            Check("pan115.parse.cdn_no_pwd",
                r != null && r.ShareId == "swxyz98765" && r.Passcode == "");

            r = Pan115ShareLink.Parse("https://www.115rc.com/s/swrc123456?pwd=wxyz");
            Check("pan115.parse.rc_pwd",
                r != null && r.ShareId == "swrc123456" && r.Passcode == "wxyz");

            // 口令形式 https://115.com/{code}-{pwd}/
            r = Pan115ShareLink.Parse("https://115.com/swabcd1234-ab12/");
            Check("pan115.parse.command",
                r != null && r.ShareId == "swabcd1234" && r.Passcode == "ab12");

            // hash 路由
            r = Pan115ShareLink.Parse("https://115.com/#/s/swhash1234?password=qwer");
            Check("pan115.parse.hash",
                r != null && r.ShareId == "swhash1234" && r.Passcode == "qwer");

            // 整段文案 + 中文提取码
            r = Pan115ShareLink.Parse("【115】文件 链接：https://anxia.com/s/swanxia123 提取码：zxcv");
            Check("pan115.parse.copy_text",
                r != null && r.ShareId == "swanxia123" && r.Passcode == "zxcv");

            // 无协议头
            r = Pan115ShareLink.Parse("115.com/s/swbare1234");
            Check("pan115.parse.bare", r != null && r.ShareId == "swbare1234");

            // 伪装域名 / 非分享路径必须拒绝
            Check("pan115.parse.evil_host",
                Pan115ShareLink.Parse("https://115.com.evil.com/s/swabcd1234") == null);
            Check("pan115.parse.not_share",
                Pan115ShareLink.Parse("https://115.com/about") == null);
            Check("pan115.parse.other_pan",
                Pan115ShareLink.Parse("https://pan.quark.cn/s/abcdef") == null);
            Check("pan115.host",
                Pan115ShareLink.IsPan115Host("my.115.com")
                && !Pan115ShareLink.IsPan115Host("115.com.evil.com"));
        }

        // ── 粘贴登录识别 ──────────────────────────────────────────
        private static void TestPan115LoginPaste()
        {
            var p = Pan115LoginPaste.Parse(Fake115Cookie);
            Check("pan115.paste.full",
                p.Complete && p.Warning == ""
                && p.Cookie.StartsWith("UID=12345_", StringComparison.Ordinal));

            p = Pan115LoginPaste.Parse(
                "GET / HTTP/1.1\r\nHost: 115.com\r\nCookie: " + Fake115Cookie + "\r\nAccept: */*");
            Check("pan115.paste.header_dump", p.Complete);

            p = Pan115LoginPaste.Parse(
                "curl 'https://webapi.115.com/files' -H 'cookie: " + Fake115Cookie + "'");
            Check("pan115.paste.curl", p.Complete);

            p = Pan115LoginPaste.Parse("UID=12345_x_y; CID=fakecid");
            Check("pan115.paste.missing_seid",
                !p.Complete && p.HasUid && p.Warning.IndexOf("SEID", StringComparison.Ordinal) >= 0);

            p = Pan115LoginPaste.Parse("hello world");
            Check("pan115.paste.garbage",
                p.Cookie == "" && p.Warning.IndexOf("UID", StringComparison.Ordinal) >= 0);

            // 属性段不能混进结果
            p = Pan115LoginPaste.Parse(Fake115Cookie + "; path=/; domain=.115.com; expires=Wed, 01 Jan 2030 00:00:00 GMT");
            Check("pan115.paste.attrs_stripped",
                p.Complete && p.Cookie.IndexOf("path=", StringComparison.Ordinal) < 0
                && p.Cookie.IndexOf("domain=", StringComparison.Ordinal) < 0);
        }

        // ── 会话 / 下载头 ─────────────────────────────────────────
        private static void TestPan115SessionAndHeaders()
        {
            var s = new Pan115Session(Fake115Cookie);
            Check("pan115.session.state",
                s.HasSession && s.IsComplete && s.UserId == "12345");

            // 续期合并：同名非空更新；空值与 path 绑定下载 Cookie 不合并
            bool changed = s.MergeSetCookies(new[]
            {
                "CID=newcid; path=/; domain=.115.com",
                "SEID=; path=/",
                "UID=99999_1_x; path=/files/abc",
                "OTHER=zzz; path=/",
            });
            Check("pan115.session.renewal",
                changed && s.Get("CID") == "newcid"
                && s.Get("SEID") == "fakeseid"
                && s.UserId == "12345"
                && s.BuildCookieString().IndexOf("OTHER", StringComparison.Ordinal) < 0);

            // 下载头：GuestCookie 优先，UA 115Browser，Referer 115.com
            var h = Pan115Session.BuildDownloadHeaders("guest=1", Fake115Cookie);
            Check("pan115.dlhdr.guest_first",
                h["Cookie"] == "guest=1"
                && h["User-Agent"] == Pan115Constants.ClientUa
                && h["Referer"] == "https://115.com/");
            h = Pan115Session.BuildDownloadHeaders("", Fake115Cookie);
            Check("pan115.dlhdr.account_fallback", h["Cookie"] == Fake115Cookie);
            h = Pan115Session.BuildDownloadHeaders("", "");
            Check("pan115.dlhdr.no_cookie_omitted", !h.ContainsKey("Cookie"));

            Check("pan115.guest_cookie_extract",
                Pan115Client.ExtractGuestCookie(new[]
                {
                    "a=1; path=/",
                    "dl=xyz; path=/files/abc; domain=.115cdn.net",
                }) == "dl=xyz");
            Check("pan115.conn_limit",
                Pan115Client.ParseConnLimit("https://cdn.example/f?c=4&x=1") == 4
                && Pan115Client.ParseConnLimit("https://cdn.example/f?c=0") == 0
                && Pan115Client.ParseConnLimit("https://cdn.example/f") == 0);
        }

        // ── 加密形态 / 错误翻译 / 条目映射 ────────────────────────
        private static void TestPan115CryptoAndErrors()
        {
            var key = new byte[16];
            for (int i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
            string enc1 = Pan115Crypto.Encode("{\"pickcode\":\"abc\"}", key);
            string enc2 = Pan115Crypto.Encode("{\"pickcode\":\"abc\"}", key);
            Check("pan115.crypto.encode_deterministic_block",
                enc1 == enc2 && Convert.FromBase64String(enc1).Length == 128);
            Check("pan115.crypto.encode_key_len",
                Throws<ArgumentException>(() => Pan115Crypto.Encode("x", new byte[8])));
            Check("pan115.crypto.decode_garbage",
                Throws<Exception>(() => Pan115Crypto.Decode("!!!not-base64!!!", key)));

            // 错误翻译：提取码 / 失效 / 容量 / 风控 / 登录 / 版本过低
            Check("pan115.err.passcode",
                Throws<PasscodeRequiredException>(() => Pan115Client.CheckState(
                    PanJson.Deserialize("{\"state\":false,\"errno\":4100008,\"error\":\"提取码错误\"}"))));
            Check("pan115.err.share_invalid",
                ThrowsCode("4100002", () => Pan115Client.CheckState(
                    PanJson.Deserialize("{\"state\":false,\"errno\":1,\"error\":\"分享已取消\"}"))));
            Check("pan115.err.no_space",
                ThrowsCode("NoSpace", () => Pan115Client.CheckState(
                    PanJson.Deserialize("{\"state\":false,\"errno\":1,\"error\":\"空间不足\"}"))));
            Check("pan115.err.risk",
                ThrowsCode("Risk", () => Pan115Client.CheckState(
                    PanJson.Deserialize("{\"state\":false,\"errno\":1,\"error\":\"操作频繁，请验证\"}"))));
            Check("pan115.err.login",
                ThrowsCode("990001", () => Pan115Client.CheckState(
                    PanJson.Deserialize("{\"state\":false,\"errno\":990001,\"error\":\"未登录\"}"))));
            Check("pan115.err.ok_no_state",
                Pan115Client.CheckState(
                    PanJson.Deserialize("{\"errno\":0,\"data\":{}}")) != null);

            // 非 JSON 带状态码
            string msg = null;
            try { Pan115Client.ParseJsonResponse("<html>verify</html>", 200); }
            catch (QuarkApiException ex) { msg = ex.Message; }
            Check("pan115.err.non_json_status",
                msg != null && msg.IndexOf("HTTP 200", StringComparison.Ordinal) >= 0
                && msg.IndexOf("非 JSON", StringComparison.Ordinal) >= 0, msg);
            Check("pan115.err.http_503",
                ThrowsCode("503", () => Pan115Client.ParseJsonResponse("<html/>", 503)));

            // 条目映射
            var dir = Pan115Client.ParseShareEntry(PanJson.Deserialize(
                "{\"cid\":\"111\",\"n\":\"目录甲\",\"fc\":0}"));
            var file = Pan115Client.ParseShareEntry(PanJson.Deserialize(
                "{\"fid\":\"222\",\"n\":\"a.bin\",\"s\":123,\"fc\":1,\"pc\":\"pick222\",\"sha1\":\"abc\"}"));
            Check("pan115.entry.share",
                dir != null && dir.IsDir && dir.Fid == "111"
                && file != null && !file.IsDir && file.Fid == "222"
                && file.Size == 123 && file.Token == "pick222" && file.Sha1 == "abc");
            var own = Pan115Client.ParseOwnEntry(PanJson.Deserialize(
                "{\"fid\":\"333\",\"n\":\"b.bin\",\"s\":456,\"pc\":\"pick333\"}"));
            Check("pan115.entry.own",
                own != null && !own.IsDir && own.Token == "pick333" && own.Size == 456);

            // 转存对账：同名不同大小不串
            var targets = new List<PanFileEntry>
            {
                new PanFileEntry { Fid = "1", Name = "a.bin", Size = 100 },
                new PanFileEntry { Fid = "2", Name = "a.bin", Size = 200 },
            };
            var saved = new List<QuarkFileEntry>
            {
                new QuarkFileEntry { Fid = "s2", Name = "a.bin", Size = 200 },
                new QuarkFileEntry { Fid = "s1", Name = "a.bin", Size = 100 },
            };
            var matched = Pan115Client.MatchSaved(targets, saved);
            Check("pan115.match_saved_same_name",
                matched != null && matched[0].Fid == "s1" && matched[1].Fid == "s2");
            Check("pan115.match_saved_missing",
                Pan115Client.MatchSaved(targets,
                    new List<QuarkFileEntry> { saved[0] }) == null);

            // downurl 明文解析（分享 / 自有）
            var shareLink = Pan115Client.ParseShareDownUrlResponse(
                "{\"fn\":\"a.bin\",\"fs\":123,\"sha1\":\"abc\","
                + "\"url\":{\"url\":\"https://cdn.example/a?c=4\"}}",
                file, "guest=1");
            Check("pan115.downurl.share_parse",
                shareLink.DownloadUrl == "https://cdn.example/a?c=4"
                && shareLink.GuestCookie == "guest=1"
                && shareLink.MaxConnections == 4 && shareLink.Size == 123);
            var ownLink = Pan115Client.ParseOwnDownUrlResponse(
                "{\"333\":{\"file_name\":\"b.bin\",\"file_size\":456,\"sha1\":\"def\","
                + "\"url\":{\"url\":\"https://cdn.example/b\"}}}",
                new PanFileEntry { Fid = "333", Name = "b.bin", Size = 456 }, "");
            Check("pan115.downurl.own_parse",
                ownLink.DownloadUrl == "https://cdn.example/b" && ownLink.Sha1 == "def");

            // 登录分类：990001 失效；提取码/风控不判失效
            Check("pan115.login_classify",
                Pan115LoginClassifier.FromException(
                    new QuarkApiException("115 登录已失效", "990001")).Status
                    == PanLoginStatus.Expired
                && Pan115LoginClassifier.FromException(
                    new QuarkApiException("115 请求受限，请完成验证", "Risk")).Status
                    != PanLoginStatus.Expired);
        }

        private static bool Throws<T>(Action action) where T : Exception
        {
            try { action(); return false; }
            catch (T) { return true; }
            catch { return false; }
        }

        private static bool ThrowsCode(string code, Action action)
        {
            try { action(); return false; }
            catch (QuarkApiException ex)
            {
                return string.Equals(ex.Code as string, code, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        // ── Mock 契约流程 ─────────────────────────────────────────
        private static void TestPan115MockFlow()
        {
            int deleteCalls = 0;
            int delete777Calls = 0;

            using (var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                string body = req.Body ?? "";

                if (path.StartsWith("/user/info", StringComparison.Ordinal))
                    return new MockHttpServer.MockResponse(
                        "{\"state\":true,\"data\":\"测试昵称\"}")
                        .WithHeader("Set-Cookie", "CID=renewedcid; path=/; domain=.115.com")
                        .WithHeader("Set-Cookie", "SEID=; path=/");

                if (path.StartsWith("/share/snap", StringComparison.Ordinal))
                {
                    if (path.IndexOf("share_code=badpwd", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"state\":false,\"errno\":4100008,\"error\":\"提取码错误\"}");
                    if (path.IndexOf("share_code=htmlpage", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse("<html>verify</html>");
                    if (path.IndexOf("offset=100", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"state\":true,\"data\":{\"count\":102,\"list\":["
                            + "{\"cid\":\"9001\",\"n\":\"子目录\",\"fc\":0},"
                            + "{\"fid\":\"f101\",\"n\":\"a.bin\",\"s\":123,\"fc\":1,\"pc\":\"pick101\"}]}}");
                    // 第一页满 100 条，触发分页
                    var sb = new StringBuilder(
                        "{\"state\":true,\"data\":{\"count\":102,"
                        + "\"userinfo\":{\"user_id\":\"777\"},\"list\":[");
                    for (int i = 0; i < 100; i++)
                    {
                        if (i > 0) sb.Append(',');
                        sb.Append("{\"fid\":\"f").Append(i)
                          .Append("\",\"n\":\"file").Append(i)
                          .Append(".bin\",\"s\":10,\"fc\":1,\"pc\":\"pick").Append(i)
                          .Append("\"}");
                    }
                    sb.Append("]}}");
                    return new MockHttpServer.MockResponse(sb.ToString());
                }

                if (path.StartsWith("/files/index_info", StringComparison.Ordinal))
                    return new MockHttpServer.MockResponse(
                        "{\"state\":true,\"data\":{\"space_info\":{"
                        + "\"all_total\":{\"size\":1000000},\"all_use\":{\"size\":250000}}}}");

                if (path.StartsWith("/files/add", StringComparison.Ordinal))
                    return new MockHttpServer.MockResponse(
                        "{\"state\":true,\"cid\":\"901\"}");

                if (path.StartsWith("/share/receive", StringComparison.Ordinal))
                {
                    if (body.IndexOf("share_code=nospace", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"state\":false,\"errno\":1,\"error\":\"空间不足\"}");
                    return new MockHttpServer.MockResponse("{\"state\":true}");
                }

                if (path.StartsWith("/app/share/downurl", StringComparison.Ordinal))
                    return new MockHttpServer.MockResponse(
                        "{\"state\":true,\"data\":\"PLAIN_SHARE\"}")
                        .WithHeader("Set-Cookie", "dl=guestshare; path=/files/a; domain=.115cdn.net");

                if (path.StartsWith("/app/chrome/downurl", StringComparison.Ordinal))
                    return new MockHttpServer.MockResponse(
                        "{\"state\":true,\"data\":\"PLAIN_OWN\"}")
                        .WithHeader("Set-Cookie", "dl=guestown; path=/files/b; domain=.115cdn.net");

                if (path.StartsWith("/rb/delete", StringComparison.Ordinal))
                {
                    deleteCalls++;
                    if (body.IndexOf("777", StringComparison.Ordinal) >= 0
                        && ++delete777Calls == 1)
                        return new MockHttpServer.MockResponse(
                            "{\"state\":false,\"errno\":800007,\"error\":\"需要确认\"}");
                    return new MockHttpServer.MockResponse("{\"state\":true}");
                }

                if (path.StartsWith("/files?", StringComparison.Ordinal))
                {
                    if (path.IndexOf("cid=901", StringComparison.Ordinal) >= 0)
                        return new MockHttpServer.MockResponse(
                            "{\"state\":true,\"count\":1,\"data\":["
                            + "{\"fid\":\"555\",\"n\":\"a.bin\",\"s\":123,\"pc\":\"pick555\"}]}");
                    return new MockHttpServer.MockResponse(
                        "{\"state\":true,\"count\":2,\"data\":["
                        + "{\"cid\":\"900\",\"n\":\"GeZi\",\"fc\":0},"
                        + "{\"fid\":\"333\",\"n\":\"b.bin\",\"s\":456,\"pc\":\"pick333\"}]}");
                }

                return new MockHttpServer.MockResponse("{\"state\":true}");
            }))
            {
                // 解码接缝：mock 回明文标记，这里直通成 downurl 明文 JSON
                Func<string, byte[], string> decoder = (enc, key) =>
                    enc == "PLAIN_SHARE"
                        ? "{\"fn\":\"a.bin\",\"fs\":123,\"sha1\":\"abc\","
                          + "\"url\":{\"url\":\"https://cdn.example/a?c=4\"}}"
                        : "{\"555\":{\"file_name\":\"a.bin\",\"file_size\":123,"
                          + "\"sha1\":\"abc\",\"url\":{\"url\":\"https://cdn.example/own?c=2\"}}}";

                using (var client = new Pan115Client(Fake115Cookie,
                    server.BaseUrl, server.BaseUrl, server.BaseUrl, decoder))
                {
                    Check("pan115.client.identity",
                        client.Kind == PanKind.Pan115
                        && client.DisplayName == "115网盘"
                        && client.IsLoggedIn && client.AccountId == "12345"
                        && client.Capabilities.TransferFree
                        && client.Capabilities.SupportsPasscode);

                    bool credChanged = false;
                    client.CredentialChanged += () => credChanged = true;
                    var (ok, nick) = client.ValidateAsync().GetAwaiter().GetResult();
                    Check("pan115.mock.validate_renewal",
                        ok && nick == "测试昵称" && credChanged
                        && client.CookieStr.IndexOf("CID=renewedcid", StringComparison.Ordinal) >= 0
                        && client.CookieStr.IndexOf("SEID=fakeseid", StringComparison.Ordinal) >= 0);

                    // 分享列目录分页（100 + 2）
                    var shareRef = new PanShareRef
                    {
                        Kind = PanKind.Pan115,
                        ShareId = "swabcd1234",
                        Passcode = "abcd",
                    };
                    var entries = client.ListShareAsync(shareRef, "0")
                        .GetAwaiter().GetResult();
                    Check("pan115.mock.list_share_paged",
                        entries.Count == 102 && entries[100].IsDir
                        && entries[101].Fid == "f101" && entries[101].Token == "pick101",
                        "count=" + entries.Count);
                    var snapReq = server.Requests.Find(
                        r => (r.Path ?? "").StartsWith("/share/snap", StringComparison.Ordinal));
                    Check("pan115.mock.list_share_headers",
                        snapReq != null
                        && (snapReq.Header("Cookie") ?? "").IndexOf("UID=", StringComparison.Ordinal) >= 0
                        && (snapReq.Header("Referer") ?? "").IndexOf("/s/swabcd1234", StringComparison.Ordinal) >= 0
                        && (snapReq.Header("User-Agent") ?? "").IndexOf("Chrome/127", StringComparison.Ordinal) >= 0);

                    // 提取码错 / 非 JSON
                    Check("pan115.mock.passcode_error",
                        Throws<PasscodeRequiredException>(() =>
                            client.ListShareAsync(new PanShareRef
                            {
                                Kind = PanKind.Pan115, ShareId = "badpwd", Passcode = "xxxx",
                            }, "0").GetAwaiter().GetResult()));
                    string htmlMsg = null;
                    try
                    {
                        client.ListShareAsync(new PanShareRef
                        {
                            Kind = PanKind.Pan115, ShareId = "htmlpage",
                        }, "0").GetAwaiter().GetResult();
                    }
                    catch (QuarkApiException ex) { htmlMsg = ex.Message; }
                    Check("pan115.mock.non_json",
                        htmlMsg != null
                        && htmlMsg.IndexOf("HTTP 200", StringComparison.Ordinal) >= 0, htmlMsg);

                    // 转存优先取链
                    var file = new PanFileEntry
                    {
                        Fid = "f101", Name = "a.bin", Size = 123, Token = "pick101",
                    };
                    var links = client.GetShareDownloadLinksAsync(
                        shareRef, new List<PanFileEntry> { file }).GetAwaiter().GetResult();
                    var link = links.Count == 1 ? links[0] : null;
                    Check("pan115.mock.save_share_link",
                        link != null && link.Fid == "f101"
                        && link.StoredId == "901" && link.StoredFileId == "555"
                        && link.DownloadUrl == "https://cdn.example/own?c=2"
                        && link.GuestCookie == "dl=guestown"
                        && link.MaxConnections == 2);

                    // 清理临时目录（重复 id 只删一次）
                    int before = deleteCalls;
                    client.CleanupStoredAsync(new List<string> { "901", "901" })
                        .GetAwaiter().GetResult();
                    Check("pan115.mock.cleanup_dedupe", deleteCalls == before + 1);

                    // 容量不足降级免转存
                    var noSpaceRef = new PanShareRef
                    {
                        Kind = PanKind.Pan115, ShareId = "nospace", Passcode = "abcd",
                    };
                    var freeLinks = client.GetShareDownloadLinksAsync(
                        noSpaceRef, new List<PanFileEntry> { file }).GetAwaiter().GetResult();
                    var freeLink = freeLinks.Count == 1
                        ? freeLinks[0] : null;
                    Check("pan115.mock.fallback_transfer_free",
                        freeLink != null && freeLink.StoredId == null
                        && freeLink.DownloadUrl == "https://cdn.example/a?c=4"
                        && freeLink.GuestCookie == "dl=guestshare"
                        && freeLink.MaxConnections == 4);
                    var downReq = server.Requests.FindLast(
                        r => (r.Path ?? "").StartsWith("/app/share/downurl", StringComparison.Ordinal));
                    Check("pan115.mock.downurl_request_shape",
                        downReq != null && downReq.Method == "POST"
                        && (downReq.Body ?? "").StartsWith("data=", StringComparison.Ordinal)
                        && (downReq.Header("User-Agent") ?? "").IndexOf("115Browser", StringComparison.Ordinal) >= 0);

                    // 自有盘浏览 / 容量 / 删除确认重试
                    var own = client.ListOwnDirAsync("0").GetAwaiter().GetResult();
                    Check("pan115.mock.list_own",
                        own.Count == 2 && own[0].IsDir && own[1].Token == "pick333");
                    var space = client.GetSpaceAsync().GetAwaiter().GetResult();
                    Check("pan115.mock.space",
                        space.Total == 1000000 && space.Used == 250000);
                    client.DeleteFilesAsync(new List<string> { "777" })
                        .GetAwaiter().GetResult();
                    Check("pan115.mock.delete_confirm_retry", delete777Calls == 2);

                    // 探测三态
                    var probe = client.ProbeShareAsync(shareRef).GetAwaiter().GetResult();
                    Check("pan115.mock.probe_alive", probe.IsAlive);
                    probe = client.ProbeShareAsync(new PanShareRef
                    {
                        Kind = PanKind.Pan115, ShareId = "badpwd", Passcode = "xxxx",
                    }).GetAwaiter().GetResult();
                    Check("pan115.mock.probe_invalid", probe.IsInvalid);
                }

                // 未登录 / 网络不通：不误判
                using (var anon = new Pan115Client(""))
                {
                    var (ok, _) = anon.ValidateAsync().GetAwaiter().GetResult();
                    Check("pan115.mock.validate_anon",
                        !ok && !anon.IsLoggedIn
                        && anon.LoginState.Status == PanLoginStatus.Expired);
                }
                using (var dead = new Pan115Client(Fake115Cookie,
                    "http://127.0.0.1:1", "http://127.0.0.1:1", "http://127.0.0.1:1", null))
                {
                    var probe = dead.ProbeShareAsync(new PanShareRef
                    {
                        Kind = PanKind.Pan115, ShareId = "swabcd1234",
                    }).GetAwaiter().GetResult();
                    Check("pan115.mock.probe_network_unknown",
                        probe.Status == ShareProbeStatus.Unknown);
                    var (ok, _) = dead.ValidateAsync().GetAwaiter().GetResult();
                    Check("pan115.mock.validate_network_not_expired",
                        !ok && dead.LoginState.Status != PanLoginStatus.Expired);
                }
            }
        }
    }
}
