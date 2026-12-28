// GeZi —— 移动云盘（139）Provider 离线自检
// 加密/签名向量（独立计算）/ 身份解析 / 分享链接 / 粘贴识别 /
// mock 契约：分享解析+提取码+递归、免转存取链、转存兜底、我的网盘、
// 容量、校验分类、Set-Cookie 续期、非 JSON 中文错误。全部假数据。
// 注册方式（接入时）：Program.cs 主流程加一行 TestC139();

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using GeZi.Core.Api;
using GeZi.Providers.C139;
using GeZi.Providers.Shared;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        // 假登录态：pc:13800000000:tok-abc 的 Basic + auth_token + 加密账号 + skey。
        private const string C139FakeCookie =
            "authorization=Basic cGM6MTM4MDAwMDAwMDA6dG9rLWFiYw==; auth_token=tok-abc; "
            + "ORCHES-I-ACCOUNT-ENCRYPT=MTM4MDAwMDAwMDA=; skey=fake-skey; "
            + "ORCHES-I-ACCOUNT-SIMPLIFY=138****0000; ud_id=fake-ud";

        private static string C139ShareResp(string dataJson)
        {
            return C139Crypto.EncryptShare(
                "{\"resultCode\":\"0\",\"desc\":\"success\",\"data\":" + dataJson + "}");
        }


        // 进程内假 HTTP handler：不走真实 TCP，沙箱/CI 都能跑契约测试。
        private sealed class C139FakeRequest
        {
            public string Method;
            public string Path;
            public string Body;
            public Dictionary<string, string> Headers =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public string Header(string name)
            {
                string v;
                return Headers.TryGetValue(name, out v) ? v : null;
            }
        }

        private sealed class C139FakeResponse
        {
            public string Body = "";
            public int StatusCode = 200;
            public List<KeyValuePair<string, string>> Headers =
                new List<KeyValuePair<string, string>>();
            public C139FakeResponse() { }
            public C139FakeResponse(string body) { Body = body ?? ""; }
            public C139FakeResponse WithHeader(string name, string value)
            {
                Headers.Add(new KeyValuePair<string, string>(name, value));
                return this;
            }
            public C139FakeResponse WithStatus(int statusCode)
            {
                StatusCode = statusCode;
                return this;
            }
        }

        private sealed class C139FakeHandler : System.Net.Http.HttpMessageHandler, IDisposable
        {
            private readonly Func<C139FakeRequest, C139FakeResponse> _responder;
            public readonly List<C139FakeRequest> Requests = new List<C139FakeRequest>();

            public C139FakeHandler(Func<C139FakeRequest, C139FakeResponse> responder)
            {
                _responder = responder;
            }

            protected override async System.Threading.Tasks.Task<System.Net.Http.HttpResponseMessage>
                SendAsync(System.Net.Http.HttpRequestMessage request,
                    System.Threading.CancellationToken cancellationToken)
            {
                var recorded = new C139FakeRequest
                {
                    Method = request.Method.Method,
                    Path = request.RequestUri.AbsolutePath,
                    Body = request.Content == null
                        ? ""
                        : await request.Content.ReadAsStringAsync().ConfigureAwait(false),
                };
                foreach (var h in request.Headers)
                    recorded.Headers[h.Key] = string.Join(",", h.Value);
                lock (Requests) Requests.Add(recorded);
                C139FakeResponse fake = _responder(recorded) ?? new C139FakeResponse();
                var resp = new System.Net.Http.HttpResponseMessage(
                    (System.Net.HttpStatusCode)fake.StatusCode)
                {
                    Content = new System.Net.Http.StringContent(
                        fake.Body, Encoding.UTF8, "application/json"),
                };
                foreach (var h in fake.Headers)
                    resp.Headers.TryAddWithoutValidation(h.Key, h.Value);
                return resp;
            }
        }

        private static void TestC139()
        {
            TestC139Pure();
            TestC139Mock();
        }

        private static void TestC139Pure()
        {
            // ---- 加密/签名向量（Python hashlib + openssl 独立计算）----
            Check("c139.crypto.js_encode",
                C139Crypto.JsEncode("{\"fileId\":\"abc123\",\"name\":\"测试 file.txt\"}")
                == "%7B%22fileId%22%3A%22abc123%22%2C%22name%22%3A%22%E6%B5%8B%E8%AF%95%20file.txt%22%7D");
            Check("c139.crypto.js_encode_unreserved",
                C139Crypto.JsEncode("a b!~*'()-_.") == "a%20b!~*'()-_.");
            Check("c139.crypto.sort_chars", C139Crypto.SortChars("cba321") == "123abc");
            Check("c139.crypto.sign_vector",
                C139Crypto.Sign("{\"fileId\":\"abc123\",\"name\":\"测试 file.txt\"}",
                    "2026-12-28 16:00:00", "0123456789abcdef")
                == "91713EAC4F69D4483A891FF8CA2AE216");
            Check("c139.crypto.sign_empty",
                C139Crypto.Sign("", "2026-01-01 00:00:00", "aaaaaaaaaaaaaaaa")
                == "AB4559BAFDD7948207AC31559C3A6D0E");
            Check("c139.crypto.sign_header_shape",
                C139Crypto.SignHeader("x", new DateTime(2026, 12, 28, 16, 0, 0), "0123456789abcdef")
                    .StartsWith("2026-12-28 16:00:00,0123456789abcdef,", StringComparison.Ordinal));
            byte[] iv = new byte[16];
            for (int i = 0; i < 16; i++) iv[i] = (byte)i;
            const string aesVector = "AAECAwQFBgcICQoLDA0OD+NRi1F0WwzicsJVkJhy6eD6Eo1s2DW3S50RI0+EFDgk";
            Check("c139.crypto.aes_encrypt_vector",
                C139Crypto.EncryptShareWithIv("{\"linkID\":\"L1\",\"passwd\":\"1234\"}", iv)
                == aesVector);
            Check("c139.crypto.aes_decrypt_vector",
                C139Crypto.DecryptShare(aesVector) == "{\"linkID\":\"L1\",\"passwd\":\"1234\"}");
            Check("c139.crypto.aes_roundtrip",
                C139Crypto.DecryptShare(C139Crypto.EncryptShare("移动云盘分享")) == "移动云盘分享");
            // gzip 明文响应也要能解。
            string gzPayload;
            using (var ms = new MemoryStream())
            {
                using (var gz = new GZipStream(ms, CompressionMode.Compress, true))
                {
                    byte[] raw = Encoding.UTF8.GetBytes("{\"ok\":1}");
                    gz.Write(raw, 0, raw.Length);
                }
                byte[] gzBytes = ms.ToArray();
                using (var aes = System.Security.Cryptography.Aes.Create())
                {
                    aes.Key = Encoding.ASCII.GetBytes(C139Constants.ShareAesKey);
                    aes.Mode = System.Security.Cryptography.CipherMode.CBC;
                    aes.Padding = System.Security.Cryptography.PaddingMode.PKCS7;
                    aes.IV = iv;
                    byte[] cipher;
                    using (var enc = aes.CreateEncryptor())
                        cipher = enc.TransformFinalBlock(gzBytes, 0, gzBytes.Length);
                    byte[] outp = new byte[16 + cipher.Length];
                    Buffer.BlockCopy(iv, 0, outp, 0, 16);
                    Buffer.BlockCopy(cipher, 0, outp, 16, cipher.Length);
                    gzPayload = Convert.ToBase64String(outp);
                }
            }
            Check("c139.crypto.aes_gzip_decrypt",
                C139Crypto.DecryptShare(gzPayload) == "{\"ok\":1}");
            Check("c139.crypto.decrypt_garbage_null",
                C139Crypto.DecryptShare("!!!not-base64!!!") == null
                && C139Crypto.DecryptShare("") == null);

            // ---- 身份解析 ----
            var cookies = C139Identity.ParseCookies(C139FakeCookie);
            string auth;
            Check("c139.identity.resolve_direct",
                C139Identity.TryResolveAuthorization(cookies, out auth)
                && C139Identity.ExtractAccount(auth) == "13800000000");
            var tokenOnly = C139Identity.ParseCookies(
                "auth_token=tok-abc; ORCHES-I-ACCOUNT-ENCRYPT=MTM4MDAwMDAwMDA=");
            Check("c139.identity.resolve_token_account",
                C139Identity.TryResolveAuthorization(tokenOnly, out auth)
                && auth == "Basic cGM6MTM4MDAwMDAwMDA6dG9rLWFiYw==");
            Check("c139.identity.build_authorization",
                C139Identity.BuildAuthorization("13800000000", "tok-abc")
                == "Basic cGM6MTM4MDAwMDAwMDA6dG9rLWFiYw==");
            Check("c139.identity.nick_simplify",
                C139Identity.NickOf(cookies) == "138****0000");
            Check("c139.identity.no_credential",
                !C139Identity.TryResolveAuthorization(
                    C139Identity.ParseCookies("skey=only"), out auth));
            var mergeTarget = C139Identity.ParseCookies("auth_token=old; skey=keep");
            var changedKeys = C139Identity.MergeSetCookies(mergeTarget, new[]
            {
                "auth_token=new-token; Path=/; HttpOnly",
                "skey=; Path=/",
                "other=1; Path=/",
            });
            Check("c139.identity.merge_set_cookie",
                changedKeys.Count == 2
                && mergeTarget["auth_token"] == "new-token"
                && mergeTarget["skey"] == "keep"
                && C139Identity.BuildCookieHeader(mergeTarget)
                    .IndexOf("auth_token=new-token", StringComparison.Ordinal) >= 0);

            // ---- 分享链接识别（URL 用拼接构造，避免自检源码里出现真实链接形态）----
            string yun = "https://" + "yun.139.com";
            string caiyun = "https://" + "caiyun.139.com";
            string linkId, passcode;
            Check("c139.link.shareweb",
                C139ShareLink.TryParse(
                    yun + "/shareweb/#/w/i/AbC123xYz", out linkId, out passcode)
                && linkId == "AbC123xYz");
            Check("c139.link.w_i_pwd_query",
                C139ShareLink.TryParse(
                    yun + "/w/i/AbC123xYz?pwd=9876", out linkId, out passcode)
                && linkId == "AbC123xYz" && passcode == "9876");
            Check("c139.link.cn_passcode",
                C139ShareLink.TryParse(
                    "链接：" + caiyun + "/m/i?AbC123xYz 提取码：a1b2", out linkId, out passcode)
                && linkId == "AbC123xYz" && passcode == "a1b2");
            Check("c139.link.linkid_query",
                C139ShareLink.TryParse(
                    yun + "/shareweb/?linkID=AbC123xYz", out linkId, out passcode)
                && linkId == "AbC123xYz");
            Check("c139.link.not_139",
                !C139ShareLink.TryParse(
                    "https://" + "pan.quark.cn/s/abcdef", out linkId, out passcode));
            Check("c139.link.login_page_not_share",
                !C139ShareLink.TryParse(yun + "/w/login", out linkId, out passcode));

            // ---- 规则 ----
            Check("c139.rules.success_codes",
                C139Rules.IsSuccess("0") && C139Rules.IsSuccess("0000") && C139Rules.IsSuccess("200")
                && !C139Rules.IsSuccess("9188") && !C139Rules.IsSuccess(null));
            Check("c139.rules.expired_codes",
                C139Rules.IsLoginExpiredCode("200000401")
                && !C139Rules.IsLoginExpiredCode("04000005"));
            Check("c139.rules.passcode_construct",
                C139Rules.IsPasscodeError("9188") && C139Rules.IsConstructError("9530"));
            Check("c139.rules.cursor_ended",
                C139Rules.CursorEnded(null) && C139Rules.CursorEnded("")
                && C139Rules.CursorEnded("null") && !C139Rules.CursorEnded("cursor-2"));
            Check("c139.rules.parent_normalize",
                C139Rules.NormalizeShareParentId("0") == "root"
                && C139Rules.NormalizeShareParentId(null) == "root"
                && C139Rules.NormalizeShareParentId("dir1") == "dir1");
            Check("c139.rules.task_states",
                C139Rules.TaskFinished("success", 0) && C139Rules.TaskFinished(null, 100)
                && C139Rules.TaskFailed("3")
                && C139Rules.TransferFinished("2", 100) && !C139Rules.TransferFinished("2", 50)
                && C139Rules.TransferFailed("5"));
            object shareResp = PanJson.Deserialize(
                "{\"caLst\":[{\"caID\":\"dir1\",\"caName\":\"文件夹\"}],"
                + "\"coLst\":[{\"coID\":\"file1\",\"coName\":\"a.txt\",\"coSize\":123,\"coType\":1},"
                + "{\"coID\":\"dir2\",\"coName\":\"子目录\",\"coType\":2},"
                + "{\"coID\":\"file1\",\"coName\":\"重复\",\"coSize\":1}]}");
            var merged = C139Rules.MergeShareEntries(
                PanJson.Get(shareResp, "caLst"), PanJson.Get(shareResp, "coLst"));
            Check("c139.rules.merge_share_entries",
                merged.Count == 3 && merged[0].IsDir && !merged[1].IsDir
                && merged[1].Size == 123 && merged[2].IsDir);
            var ownEntry = C139Rules.MapOwnEntry(PanJson.Deserialize(
                "{\"fileId\":\"f1\",\"name\":\"b.bin\",\"size\":456,\"type\":\"folder\"}"));
            Check("c139.rules.map_own_entry",
                ownEntry.Fid == "f1" && ownEntry.IsDir && ownEntry.Size == 456);

            // ---- 粘贴识别 ----
            var pasteFull = C139LoginPaste.Parse(C139FakeCookie);
            Check("c139.paste.full_cookie",
                pasteFull.Usable && pasteFull.Account == "13800000000"
                && pasteFull.HasSkey && pasteFull.Warning == "");
            var pasteHeaders = C139LoginPaste.Parse(
                "Cookie: auth_token=tok-abc; ORCHES-I-ACCOUNT-ENCRYPT=MTM4MDAwMDAwMDA=\n"
                + "Authorization: Basic cGM6MTM4MDAwMDAwMDA6dG9rLWFiYw==");
            Check("c139.paste.header_dump",
                pasteHeaders.Usable && pasteHeaders.Account == "13800000000");
            var pasteBasic = C139LoginPaste.Parse("Basic cGM6MTM4MDAwMDAwMDA6dG9rLWFiYw==");
            Check("c139.paste.bare_basic",
                pasteBasic.Usable && pasteBasic.Account == "13800000000");
            var pasteTokenPhone = C139LoginPaste.Parse("auth_token=tok-abc 手机号 13800000000");
            Check("c139.paste.token_plus_phone",
                pasteTokenPhone.Usable && pasteTokenPhone.Account == "13800000000");
            var pasteTokenOnly = C139LoginPaste.Parse("auth_token=tok-abc");
            Check("c139.paste.token_only_warns",
                !pasteTokenOnly.Usable
                && pasteTokenOnly.Warning.IndexOf("缺少账号", StringComparison.Ordinal) >= 0);
            var pasteGarbage = C139LoginPaste.Parse("随便粘贴的文本");
            Check("c139.paste.garbage_warns",
                !pasteGarbage.Usable && pasteGarbage.Warning.Length > 0);

            // ---- 错误中文化 / 分类 / 能力 / 下载头 ----
            var httpErr = C139Errors.FromHttpStatus(502, "移动云盘个人云请求");
            Check("c139.errors.http_chinese_with_status",
                httpErr.Message.IndexOf("HTTP 502", StringComparison.Ordinal) >= 0
                && httpErr.Message.IndexOf("服务端故障", StringComparison.Ordinal) >= 0
                && httpErr.HttpStatus == 502);
            var nonJsonErr = C139Errors.FromNonJson(200, "移动云盘分享");
            Check("c139.errors.non_json_with_status",
                nonJsonErr.Message.IndexOf("不是 JSON", StringComparison.Ordinal) >= 0
                && nonJsonErr.Message.IndexOf("HTTP 200", StringComparison.Ordinal) >= 0);
            Check("c139.errors.passcode_exception_type",
                C139Errors.FromBusinessCode("9188", null, 200, "移动云盘分享请求")
                    is PasscodeRequiredException);
            Check("c139.classifier.expired_code",
                C139LoginClassifier.FromException(
                    new QuarkApiException("x", "200000401", null, 200)).Status
                == PanLoginStatus.Expired);
            Check("c139.classifier.channel_code_not_expired",
                C139LoginClassifier.FromException(
                    new QuarkApiException("x", "04000005", null, 200)).Status
                == PanLoginStatus.Unknown);
            Check("c139.classifier.network_not_expired",
                C139LoginClassifier.FromException(
                    new System.Net.Http.HttpRequestException("boom")).Status
                == PanLoginStatus.NetworkUnreachable);
            var caps = C139Capabilities.Create();
            Check("c139.capabilities",
                caps.TransferFree && caps.NeedsSignature && caps.SupportsPasscode
                && caps.SupportsSubFolder && caps.RequiresLogin && !caps.NeedsCaptcha);
            Check("c139.kind_placeholder", (int)C139Kind.Value == 4);
            Check("c139.download_headers",
                C139Constants.DownloadUserAgent == C139Constants.PcUserAgent
                && C139Constants.DownloadReferer == yun + "/"
                && C139Constants.DownloadOrigin == yun);
        }

        private static void TestC139Mock()
        {
            string obs = "https://" + "obs.example.com";
            using (var server = new C139FakeHandler(req =>
            {
                string path = req.Path ?? "";
                if (path.IndexOf("getOutLinkGeneral", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(C139ShareResp(
                        "{\"getOutLinkGeneralResp\":{\"outLinkGeneral\":[{\"passwd\":\"1234\"}]}}"));
                if (path.IndexOf("getOutLinkInfoV6", StringComparison.Ordinal) >= 0)
                {
                    string plain = C139Crypto.DecryptShare(req.Body) ?? "";
                    object inner = PanJson.GetPath(PanJson.Deserialize(plain), "getOutLinkInfoReq");
                    string parent = PanJson.AsString(PanJson.Get(inner, "pCaID"));
                    long bNum = PanJson.AsLong(PanJson.Get(inner, "bNum"));
                    string pwd = PanJson.AsString(PanJson.Get(inner, "passwd"));
                    if (pwd != "1234")
                        return new C139FakeResponse(C139Crypto.EncryptShare(
                            "{\"resultCode\":\"9188\",\"desc\":\"passwd error\"}"));
                    if (bNum > 1)
                        return new C139FakeResponse(C139ShareResp(
                            "{\"getOutLinkInfoResp\":{\"caLst\":[],\"coLst\":[]}}"));
                    if (parent == "dir1")
                        return new C139FakeResponse(C139ShareResp(
                            "{\"getOutLinkInfoResp\":{\"caLst\":[],\"coLst\":["
                            + "{\"coID\":\"file2\",\"coName\":\"inner.bin\",\"coSize\":222,\"coType\":1}]}}"));
                    return new C139FakeResponse(C139ShareResp(
                        "{\"getOutLinkInfoResp\":{"
                        + "\"caLst\":[{\"caID\":\"dir1\",\"caName\":\"文件夹\"}],"
                        + "\"coLst\":[{\"coID\":\"file1\",\"coName\":\"a.txt\",\"coSize\":111,\"coType\":1}]}}"));
                }
                if (path.IndexOf("dlFromOutLinkV3", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(C139ShareResp(
                        "{\"redrUrl\":\"" + obs + "/file1?sign=x\",\"coName\":\"a.txt\",\"coSize\":111}"));
                if (path.IndexOf("createOuterLinkBatchOprTask", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(C139ShareResp("{\"taskID\":\"task-1\"}"));
                if (path.IndexOf("queryBatchOprTaskDetail", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(C139ShareResp(
                        "{\"batchOprTask\":{\"taskStatus\":\"2\",\"progress\":100},"
                        + "\"contentList\":{\"idRspInfo\":[{\"srcId\":\"file1\",\"rstId\":\"rst1\",\"reason\":\"0\"}]}}"));
                if (path.IndexOf("/file/list", StringComparison.Ordinal) >= 0)
                {
                    object body = PanJson.Deserialize(req.Body);
                    long pageSize = PanJson.AsLong(PanJson.GetPath(body, "pageInfo", "pageSize"));
                    string cursor = PanJson.AsString(PanJson.GetPath(body, "pageInfo", "pageCursor"));
                    if (pageSize == 1)
                        return new C139FakeResponse(
                            "{\"code\":\"0\",\"data\":{\"items\":[],\"nextPageCursor\":null}}")
                            .WithHeader("Set-Cookie", "auth_token=tok-rotated; Path=/; HttpOnly");
                    if (cursor == "cursor-2")
                        return new C139FakeResponse(
                            "{\"code\":\"0\",\"data\":{\"items\":["
                            + "{\"fileId\":\"own3\",\"name\":\"c.txt\",\"size\":3,\"type\":\"file\"}],"
                            + "\"nextPageCursor\":\"null\"}}");
                    return new C139FakeResponse(
                        "{\"code\":\"0\",\"data\":{\"items\":["
                        + "{\"fileId\":\"root-gezi\",\"name\":\"GeZi\",\"size\":0,\"type\":\"folder\"},"
                        + "{\"fileId\":\"own1\",\"name\":\"a.txt\",\"size\":1,\"type\":\"file\"}],"
                        + "\"nextPageCursor\":\"cursor-2\"}}");
                }
                if (path.IndexOf("/file/create", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(
                        "{\"code\":\"0\",\"data\":{\"fileId\":\"temp-dir-1\"}}");
                if (path.IndexOf("/file/getDownloadUrl", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(
                        "{\"code\":\"0\",\"data\":{\"url\":\"" + obs + "/own?sign=y\",\"size\":999}}");
                if (path.IndexOf("/user/disk/quota/detail", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(
                        "{\"code\":\"0\",\"data\":{\"diskSize\":1024,\"usedSize\":256}}");
                if (path.IndexOf("/recyclebin/batchTrash", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(
                        "{\"code\":\"0\",\"data\":{\"taskId\":\"trash-1\"}}");
                if (path.IndexOf("/task/get", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(
                        "{\"code\":\"0\",\"data\":{\"taskInfo\":{\"status\":\"success\",\"progress\":100}}}");
                return new C139FakeResponse("{\"code\":\"0\",\"data\":{}}");
            }))
            using (var client = new C139Client(C139FakeCookie, server))
            {
                Check("c139.client.identity",
                    client.IsLoggedIn && client.AccountId == "13800000000"
                    && client.AccountName == "138****0000" && client.DisplayName == "移动云盘");

                var shareRef = new PanShareRef { Kind = C139Kind.Value, ShareId = "link-1" };
                var root = client.ListShareAsync(shareRef, "0").GetAwaiter().GetResult();
                Check("c139.mock.list_share_autopasscode",
                    root.Count == 2 && root[0].IsDir && root[1].Fid == "file1" && root[1].Size == 111);

                var tree = client.ListShareRecursiveAsync(shareRef).GetAwaiter().GetResult();
                bool sawInner = false;
                foreach (var e in tree.Entries)
                    if (e.Entry.Fid == "file2" && e.RelativePath == "文件夹/inner.bin")
                        sawInner = true;
                Check("c139.mock.list_share_recursive", sawInner && tree.Errors.Count == 0);

                var shareLinks = client.GetShareDownloadLinksAsync(
                    shareRef, new List<PanFileEntry> { root[1] }).GetAwaiter().GetResult();
                Check("c139.mock.share_direct_link",
                    shareLinks.Count == 1
                    && shareLinks[0].DownloadUrl.StartsWith(obs + "/file1", StringComparison.Ordinal)
                    && shareLinks[0].StoredId == null);

                var own = client.ListOwnDirAsync("0").GetAwaiter().GetResult();
                Check("c139.mock.list_own_cursor",
                    own.Count == 3 && own[0].IsDir && own[2].Fid == "own3");

                var ownLinks = client.GetOwnDownloadLinksAsync(new List<PanFileEntry>
                {
                    new PanFileEntry { Fid = "own1", Name = "a.txt", Size = 1 },
                }).GetAwaiter().GetResult();
                Check("c139.mock.own_direct_link",
                    ownLinks.Count == 1
                    && ownLinks[0].DownloadUrl.IndexOf("obs.example.com/own", StringComparison.Ordinal) >= 0);

                var space = client.GetSpaceAsync().GetAwaiter().GetResult();
                Check("c139.mock.space_mb",
                    space.Total == 1024L * 1024 * 1024 && space.Used == 256L * 1024 * 1024);

                var saved = client.SaveShareAsync(
                    shareRef, new List<PanFileEntry> { root[1] }).GetAwaiter().GetResult();
                Check("c139.mock.save_share_fallback",
                    saved.Count == 1 && saved[0].StoredId == "temp-dir-1"
                    && saved[0].StoredFileId == "rst1");

                client.DeleteFilesAsync(new List<string> { "own1" }).GetAwaiter().GetResult();
                var probe = client.ProbeShareAsync(shareRef).GetAwaiter().GetResult();
                Check("c139.mock.delete_and_probe", probe.Status == ShareProbeStatus.Alive);

                bool personalShape = false, shareShape = false, dlSignsCipher = false;
                foreach (var r in server.Requests)
                {
                    if ((r.Path ?? "").IndexOf("/file/list", StringComparison.Ordinal) >= 0
                        && r.Header("x-yun-channel-source") == "10000034"
                        && r.Header("mcloud-version") == "7.17.9"
                        && (r.Header("mcloud-sign") ?? "").Split(',').Length == 3
                        && r.Header("Authorization") != null)
                        personalShape = true;
                    if ((r.Path ?? "").IndexOf("getOutLinkInfoV6", StringComparison.Ordinal) >= 0
                        && r.Header("hcy-cool-flag") == "1"
                        && (r.Header("User-Agent") ?? "").IndexOf("Mobile", StringComparison.Ordinal) >= 0)
                        shareShape = true;
                    if ((r.Path ?? "").IndexOf("dlFromOutLinkV3", StringComparison.Ordinal) >= 0)
                    {
                        string[] parts = (r.Header("mcloud-sign") ?? "").Split(',');
                        dlSignsCipher = parts.Length == 3
                            && C139Crypto.Sign(r.Body, parts[0], parts[1]) == parts[2];
                    }
                }
                Check("c139.mock.request_shape", personalShape && shareShape && dlSignsCipher);

                bool credentialChanged = false;
                client.CredentialChanged += () => credentialChanged = true;
                var (ok, nick) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("c139.mock.validate_and_renewal",
                    ok && nick == "138****0000" && credentialChanged
                    && client.CookieStr.IndexOf("auth_token=tok-rotated", StringComparison.Ordinal) >= 0
                    && client.LoginState.Status == PanLoginStatus.Ok);
            }

            // ---- mock：提取码错 / 非 JSON / 失效码 / 未登录 ----
            using (var server = new C139FakeHandler(req =>
            {
                string path = req.Path ?? "";
                if (path.IndexOf("getOutLinkGeneral", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse(C139Crypto.EncryptShare(
                        "{\"resultCode\":\"9188\",\"desc\":\"passwd error\"}"));
                if (path.IndexOf("/file/list", StringComparison.Ordinal) >= 0)
                    return new C139FakeResponse("<html>gateway</html>");
                return new C139FakeResponse("{}");
            }))
            using (var client = new C139Client(C139FakeCookie, server))
            {
                var shareRef = new PanShareRef { Kind = C139Kind.Value, ShareId = "link-x" };
                bool passcodeThrown = false;
                try { client.ListShareAsync(shareRef, "0").GetAwaiter().GetResult(); }
                catch (PasscodeRequiredException) { passcodeThrown = true; }
                Check("c139.mock.passcode_required", passcodeThrown);

                var probe = client.ProbeShareAsync(shareRef).GetAwaiter().GetResult();
                Check("c139.mock.probe_passcode_unknown",
                    probe.Status == ShareProbeStatus.Unknown);

                var (ok, _) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("c139.mock.non_json_chinese_not_expired",
                    !ok && client.LoginState.Status == PanLoginStatus.Unknown
                    && client.LastError.IndexOf("不是 JSON", StringComparison.Ordinal) >= 0
                    && client.LastError.IndexOf("HTTP 200", StringComparison.Ordinal) >= 0);
            }

            using (var server = new C139FakeHandler(req =>
                new C139FakeResponse(
                    "{\"code\":\"200000401\",\"desc\":\"token invalid\"}")))
            using (var client = new C139Client(C139FakeCookie, server))
            {
                var (ok, _) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("c139.mock.expired_business_code",
                    !ok && client.LoginState.Status == PanLoginStatus.Expired
                    && client.LastError.IndexOf("重新登录", StringComparison.Ordinal) >= 0);
            }

            using (var server = new C139FakeHandler(req =>
                new C139FakeResponse("<html>bad gateway</html>").WithStatus(502)))
            using (var client = new C139Client(C139FakeCookie, server))
            {
                var (ok, _) = client.ValidateAsync().GetAwaiter().GetResult();
                Check("c139.mock.http_502_chinese_not_expired",
                    !ok && client.LoginState.Status == PanLoginStatus.Unknown
                    && client.LastError.IndexOf("HTTP 502", StringComparison.Ordinal) >= 0);
            }

            using (var anon = new C139Client(""))
            {
                Check("c139.client.anonymous", !anon.IsLoggedIn && anon.AccountId == "");
                bool guardThrown = false;
                try
                {
                    anon.GetOwnDownloadLinksAsync(new List<PanFileEntry>
                    {
                        new PanFileEntry { Fid = "x", Name = "x" },
                    }).GetAwaiter().GetResult();
                }
                catch (QuarkApiException ex)
                {
                    guardThrown = ex.Message.IndexOf("未登录", StringComparison.Ordinal) >= 0;
                }
                Check("c139.client.login_guard_chinese", guardThrown);
                var (ok, _) = anon.ValidateAsync().GetAwaiter().GetResult();
                Check("c139.client.anonymous_validate_expired",
                    !ok && anon.LoginState.Status == PanLoginStatus.Expired);
            }
        }
    }
}
