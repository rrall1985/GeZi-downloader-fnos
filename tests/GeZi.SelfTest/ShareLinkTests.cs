// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 分享取链修复（0.0.10）的离线自测：
// ① 非 JSON 响应（412/403 网页、空体）必须抛带 HttpStatus 的异常，
//    而不是变成 null 后只报「接口返回异常」（fnOS 移植 PanJson 返回 null 的真 bug）；
// ② 批量取链「新 stoken + 解析时旧 share_fid_token」错配失败后，
//    逐文件重解析（新 stoken + 新 token 配对）回退成功，夸克与 UC 同构；
// ③ 全部失败时错误带具体 code/message/HTTP，不含 token/直链原文。
// 全部用 mock 服务器 + 假凭据，不发真实账号请求。

using System;
using System.Collections.Generic;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.Quark;
using GeZi.Providers.Shared;
using GeZi.Providers.Uc;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        /// <summary>从 mock 请求体/查询串里抠一个字符串字段（够用即可，不引 JSON 解析）。</summary>
        private static string MockField(string text, string name)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            string jsonKey = "\"" + name + "\":\"";
            int i = text.IndexOf(jsonKey, StringComparison.Ordinal);
            if (i >= 0)
            {
                int start = i + jsonKey.Length;
                int end = text.IndexOf('"', start);
                return end > start ? text.Substring(start, end - start) : "";
            }
            string queryKey = name + "=";
            i = text.IndexOf(queryKey, StringComparison.Ordinal);
            if (i >= 0)
            {
                int start = i + queryKey.Length;
                int end = text.IndexOf('&', start);
                return end > start ? text.Substring(start, end - start)
                    : text.Substring(start);
            }
            return "";
        }

        private static QuarkApiException ExpectApiException(string name, Action action)
        {
            try
            {
                action();
            }
            catch (QuarkApiException ex)
            {
                return ex;
            }
            Check(name, false, "没有抛 QuarkApiException");
            return null;
        }

        private static void TestShareLinkResponseParse()
        {
            // 412 网页：带 HttpStatus + AuthHint 文案，响应体原文不进异常
            var ex412 = ExpectApiException("shareparse.412_throws",
                () => QuarkClient.ParseApiResponse("<html>blocked SECRETHTML</html>", 412));
            Check("shareparse.412_status", ex412 != null && ex412.HttpStatus == 412);
            Check("shareparse.412_hint", ex412 != null && ex412.Message.Contains("412")
                && ex412.Message.Contains("拦截"), ex412?.Message);
            Check("shareparse.412_no_body_leak",
                ex412 != null && !ex412.Message.Contains("SECRETHTML"));

            // 401 空体 / 403 网页 / 429 网页：同样带状态码与中文提示
            var ex401 = ExpectApiException("shareparse.401_throws",
                () => QuarkClient.ParseApiResponse("", 401));
            Check("shareparse.401_status_hint", ex401 != null && ex401.HttpStatus == 401
                && ex401.Message.Contains("登录态"), ex401?.Message);
            var ex403 = ExpectApiException("shareparse.403_throws",
                () => QuarkClient.ParseApiResponse("<html>forbidden</html>", 403));
            Check("shareparse.403_status", ex403 != null && ex403.HttpStatus == 403);
            var ex429 = ExpectApiException("shareparse.429_throws",
                () => QuarkClient.ParseApiResponse("<html>slow down</html>", 429));
            Check("shareparse.429_status_hint", ex429 != null && ex429.HttpStatus == 429
                && ex429.Message.Contains("频繁"), ex429?.Message);

            // HTTP 200 但非 JSON / JSON null：也不能让 null 流到 Check()
            var ex200 = ExpectApiException("shareparse.200_html_throws",
                () => QuarkClient.ParseApiResponse("<html>login</html>", 200));
            Check("shareparse.200_html_status", ex200 != null && ex200.HttpStatus == 200
                && ex200.Message.Contains("200"), ex200?.Message);
            var exNull = ExpectApiException("shareparse.json_null_throws",
                () => QuarkClient.ParseApiResponse("null", 200));
            Check("shareparse.json_null_status", exNull != null && exNull.HttpStatus == 200);

            // JSON 正常（哪怕 code 非 0）原样返回，仍由 Check() 带 code/message 抛
            object ok = QuarkClient.ParseApiResponse(
                "{\"status\":400,\"code\":14001,\"message\":\"stoken与文件令牌不匹配\"}", 200);
            Check("shareparse.json_code_passthrough",
                PanJson.AsLong(PanJson.Get(ok, "code")) == 14001
                && PanJson.AsString(PanJson.Get(ok, "message")).Contains("不匹配"));
        }

        private static void TestShareRelDirOf()
        {
            Check("sharereldir.empty", ShareLinkFallback.ShareRelDirOf((string)null) == ""
                && ShareLinkFallback.ShareRelDirOf("") == "");
            Check("sharereldir.file_only", ShareLinkFallback.ShareRelDirOf("a.mkv") == "");
            Check("sharereldir.one_level", ShareLinkFallback.ShareRelDirOf("电影/a.mkv") == "电影");
            Check("sharereldir.two_levels",
                ShareLinkFallback.ShareRelDirOf("电影/2026/a.mkv") == "电影/2026");
            Check("sharereldir.leading_slash",
                ShareLinkFallback.ShareRelDirOf("/电影/a.mkv") == "电影");
            Check("sharereldir.backslash",
                ShareLinkFallback.ShareRelDirOf("电影\\a.mkv") == "电影");

            // 批量结果对齐：部分命中时只回退缺失文件；无 fid 的链按顺序补位
            var files = new List<PanFileEntry>
            {
                new PanFileEntry { Fid = "f1", Name = "a.mkv" },
                new PanFileEntry { Fid = "f2", Name = "b.mkv" },
                new PanFileEntry { Fid = "f3", Name = "c.mkv" },
                new PanFileEntry { Fid = "d1", Name = "电影", IsDir = true },
            };
            var plan = ShareLinkFallback.Plan(files, new List<DownloadLink>
            {
                new DownloadLink { Fid = "f2", DownloadUrl = "https://cdn.test/b" },
                new DownloadLink { Fid = "", DownloadUrl = "https://cdn.test/x" },
                new DownloadLink { Fid = "f9", DownloadUrl = "" },
            });
            Check("shareplan.partial_missing",
                plan.byIndex.Count == 2 && plan.missing.Count == 1 && plan.missing[0] == 2,
                "byIndex=" + plan.byIndex.Count + " missing=" + string.Join(",", plan.missing));
        }

        /// <summary>
        /// 夸克 mock：stoken 每次递增，share_fid_token 与签发它的 stoken 配对
        /// （TK-n 只认 ST-n）。批量取链拿新 stoken 配旧 token 必然被拒，
        /// 逐文件重解析拿到配对的新凭证后成功 —— 正是真机失败形态。
        /// </summary>
        private static MockHttpServer NewQuarkShareMock(bool fileStillThere)
        {
            int tokenSeq = 0;
            return new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                if (path.Contains("/share/sharepage/token"))
                {
                    tokenSeq++;
                    return new MockHttpServer.MockResponse(
                        "{\"status\":200,\"code\":0,\"data\":{\"stoken\":\"ST-" + tokenSeq + "\"}}");
                }
                if (path.Contains("/share/sharepage/detail"))
                {
                    string stoken = MockField(path, "stoken");
                    string pdir = MockField(path, "pdir_fid");
                    string suffix = stoken.StartsWith("ST-") ? stoken.Substring(3) : "?";
                    if (pdir == "0")
                        return new MockHttpServer.MockResponse(
                            "{\"status\":200,\"code\":0,\"metadata\":{\"_total\":1},\"data\":{\"list\":["
                            + "{\"fid\":\"d1\",\"file_name\":\"电影\",\"size\":0,\"dir\":true,\"file_type\":0,"
                            + "\"share_fid_token\":\"TD-" + suffix + "\"}]}}");
                    if (pdir == "d1" && fileStillThere)
                        return new MockHttpServer.MockResponse(
                            "{\"status\":200,\"code\":0,\"metadata\":{\"_total\":1},\"data\":{\"list\":["
                            + "{\"fid\":\"f1\",\"file_name\":\"a.mkv\",\"size\":123456,\"dir\":false,\"file_type\":1,"
                            + "\"share_fid_token\":\"TK-" + suffix + "\"}]}}");
                    return new MockHttpServer.MockResponse(
                        "{\"status\":200,\"code\":0,\"metadata\":{\"_total\":0},\"data\":{\"list\":[]}}");
                }
                if (path.Contains("/file/download"))
                {
                    string stoken = MockField(req.Body, "stoken");
                    string suffix = stoken.StartsWith("ST-") ? stoken.Substring(3) : "?";
                    if ((req.Body ?? "").Contains("\"TK-" + suffix + "\""))
                        return new MockHttpServer.MockResponse(
                            "{\"status\":200,\"code\":0,\"data\":[{\"fid\":\"f1\","
                            + "\"file_name\":\"a.mkv\",\"size\":123456,"
                            + "\"download_url\":\"https://cdn.quark.test/a.mkv?auth_key=abcdef123456&Expires=4102444800&Signature=xyz&sign=abcdef123456\"}]}");
                    return new MockHttpServer.MockResponse(
                        "{\"status\":400,\"code\":14001,\"message\":\"stoken与文件令牌不匹配\"}");
                }
                return new MockHttpServer.MockResponse(
                    "{\"status\":404,\"code\":404,\"message\":\"unexpected path\"}");
            });
        }

        private static void TestQuarkShareLinkFallback()
        {
            var diag = new List<string>();
            var oldDiag = QuarkClient.Diag;
            QuarkClient.Diag = msg => { lock (diag) diag.Add(msg); };
            try
            {
                using (var server = NewQuarkShareMock(fileStillThere: true))
                using (var client = new QuarkClient("__pus=p; __puus=u", PanKind.Quark, server.BaseUrl))
                {
                    var adapter = new QuarkProviderAdapter(client);
                    var shareRef = new PanShareRef
                    {
                        Kind = PanKind.Quark,
                        ShareId = "SHARE1",
                        Passcode = "",
                        StartFid = "0",
                    };
                    var files = new List<PanFileEntry>
                    {
                        new PanFileEntry
                        {
                            Fid = "f1", Name = "a.mkv", Size = 123456,
                            Token = "TK-OLD", Md5 = "md5-a",
                            RelativePath = "电影/a.mkv",
                        },
                    };

                    var links = adapter.GetShareDownloadLinksAsync(shareRef, files)
                        .GetAwaiter().GetResult();
                    Check("quarkfallback.link_ok", links != null && links.Count == 1
                        && links[0].DownloadUrl.StartsWith("https://cdn.quark.test/a.mkv"),
                        links == null ? "null" : "count=" + links.Count);
                    Check("quarkfallback.link_fields", links != null && links.Count == 1
                        && links[0].Fid == "f1" && links[0].Name == "a.mkv"
                        && links[0].Size == 123456 && links[0].Md5 == "md5-a");

                    var reqs = server.Requests;
                    // 重解析必须沿相对目录下钻，且取链用配对的新 stoken + 新 token
                    Check("quarkfallback.reresolve_detail",
                        reqs.Exists(r => r.Path.Contains("/share/sharepage/detail")
                            && r.Path.Contains("pdir_fid=d1")));
                    Check("quarkfallback.paired_download",
                        reqs.Exists(r => r.Path.Contains("/file/download")
                            && (r.Body ?? "").Contains("\"stoken\":\"ST-2\"")
                            && (r.Body ?? "").Contains("\"TK-2\"")));
                }
            }
            finally
            {
                QuarkClient.Diag = oldDiag;
            }

            string joined;
            lock (diag) joined = string.Join("\n", diag);
            Check("quarkfallback.diag_has_code", joined.Contains("code=14001"), joined);
            Check("quarkfallback.diag_no_secret",
                !joined.Contains("TK-2") && !joined.Contains("ST-2")
                && !joined.Contains("abcdef123456"), joined);
        }

        private static void TestQuarkShareLinkAllFail()
        {
            using (var server = NewQuarkShareMock(fileStillThere: false))
            using (var client = new QuarkClient("__pus=p; __puus=u", PanKind.Quark, server.BaseUrl))
            {
                var adapter = new QuarkProviderAdapter(client);
                var shareRef = new PanShareRef
                {
                    Kind = PanKind.Quark, ShareId = "SHARE1", Passcode = "", StartFid = "0",
                };
                var files = new List<PanFileEntry>
                {
                    new PanFileEntry
                    {
                        Fid = "f1", Name = "a.mkv", Size = 1,
                        Token = "TK-OLD", RelativePath = "电影/a.mkv",
                    },
                };

                var ex = ExpectApiException("quarkallfail.throws",
                    () => adapter.GetShareDownloadLinksAsync(shareRef, files)
                        .GetAwaiter().GetResult());
                Check("quarkallfail.specific_reason", ex != null
                    && ex.Message.Contains("14001")
                    && ex.Message.Contains("重解析失败")
                    && ex.Message != "[获取分享直链] 接口返回异常", ex?.Message);
                Check("quarkallfail.code_preserved",
                    ex != null && PanJson.AsLong(ex.Code) == 14001);
            }
        }

        private static void TestQuarkAuthRetry412()
        {
            int downloadSeq = 0;
            using (var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                if (path.Contains("/file/download"))
                {
                    downloadSeq++;
                    if (downloadSeq == 1)
                        return new MockHttpServer.MockResponse("<html>blocked</html>")
                            .WithStatus(412);
                    return new MockHttpServer.MockResponse(
                        "{\"status\":200,\"code\":0,\"data\":[{\"fid\":\"f1\","
                        + "\"file_name\":\"a.mkv\",\"size\":123456,"
                        + "\"download_url\":\"https://cdn.quark.test/a.mkv?auth_key=abcdef123456&Expires=4102444800&Signature=xyz&sign=abcdef123456\"}]}");
                }
                if (path.Contains("/account/info"))
                    return new MockHttpServer.MockResponse(
                        "{\"status\":200,\"code\":0,\"data\":{\"nickname\":\"tester\"}}");
                if (path.Contains("/1/clouddrive/config"))
                    return new MockHttpServer.MockResponse("{\"status\":200,\"code\":0,\"data\":{}}");
                return new MockHttpServer.MockResponse(
                    "{\"status\":404,\"code\":404,\"message\":\"unexpected path\"}");
            }))
            using (var client = new QuarkClient("__pus=p; __puus=u", PanKind.Quark, server.BaseUrl))
            {
                // 412 非 JSON 必须触发 RequestAsync 的鉴权重试（RefreshPuus+QuickValidate 后重试），
                // 而不是变成 null 报「接口返回异常」。重试前有 2-4 秒退避，属预期耗时。
                var links = client.GetShareDownloadAsync(
                    new List<string> { "f1" }, new List<string> { "TK-1" }, "SHARE1", "ST-1")
                    .GetAwaiter().GetResult();
                Check("quark412.auth_retry_recovers", links != null && links.Count == 1
                    && !string.IsNullOrEmpty(links[0].DownloadUrl));
                Check("quark412.download_retried", downloadSeq == 2,
                    "downloadSeq=" + downloadSeq);
            }
        }

        /// <summary>UC mock：与夸克同构的 stoken/token 配对，列表走 POST v2/detail。</summary>
        private static MockHttpServer NewUcShareMock(bool download412)
        {
            int tokenSeq = 0;
            return new MockHttpServer(req =>
            {
                string path = req.Path ?? "";
                if (path.Contains("/share/sharepage/token"))
                {
                    tokenSeq++;
                    return new MockHttpServer.MockResponse(
                        "{\"code\":200,\"data\":{\"stoken\":\"ST-" + tokenSeq + "\"}}");
                }
                if (path.Contains("/share/sharepage/v2/detail"))
                {
                    string stoken = MockField(req.Body, "stoken");
                    string pdir = MockField(req.Body, "pdir_fid");
                    string suffix = stoken.StartsWith("ST-") ? stoken.Substring(3) : "?";
                    if (pdir == "0")
                        return new MockHttpServer.MockResponse(
                            "{\"code\":200,\"metadata\":{\"_total\":1},\"data\":{\"list\":["
                            + "{\"fid\":\"d1\",\"file_name\":\"电影\",\"size\":0,\"dir\":true,\"file_type\":0,"
                            + "\"share_fid_token\":\"TD-" + suffix + "\"}]}}");
                    return new MockHttpServer.MockResponse(
                        "{\"code\":200,\"metadata\":{\"_total\":1},\"data\":{\"list\":["
                        + "{\"fid\":\"f1\",\"file_name\":\"a.mkv\",\"size\":123456,\"dir\":false,\"file_type\":1,"
                        + "\"share_fid_token\":\"TK-" + suffix + "\"}]}}");
                }
                if (path.Contains("/file/download"))
                {
                    if (download412)
                        return new MockHttpServer.MockResponse("<html>blocked SECRETHTML</html>")
                            .WithStatus(412);
                    string stoken = MockField(req.Body, "stoken");
                    string suffix = stoken.StartsWith("ST-") ? stoken.Substring(3) : "?";
                    if ((req.Body ?? "").Contains("\"TK-" + suffix + "\""))
                        return new MockHttpServer.MockResponse(
                            "{\"code\":200,\"data\":[{\"fid\":\"f1\",\"file_name\":\"a.mkv\","
                            + "\"size\":123456,"
                            + "\"download_url\":\"https://cdn.uc.test/a.mkv?auth_key=abcdef123456&Expires=4102444800&Signature=xyz&sign=abcdef123456\"}]}");
                    return new MockHttpServer.MockResponse(
                        "{\"code\":14001,\"message\":\"stoken与文件令牌不匹配\"}");
                }
                return new MockHttpServer.MockResponse(
                    "{\"code\":404,\"message\":\"unexpected path\"}");
            });
        }

        private static void TestUcShareLinkFallback()
        {
            var diag = new List<string>();
            var oldSink = UcDriveClient.DiagSink;
            UcDriveClient.DiagSink = msg => { lock (diag) diag.Add(msg); };
            try
            {
                using (var server = NewUcShareMock(download412: false))
                using (var uc = new UcDriveClient("__pus=p; __puus=u", server.BaseUrl))
                {
                    var shareRef = new PanShareRef
                    {
                        Kind = PanKind.Uc, ShareId = "SHARE1", Passcode = "", StartFid = "0",
                    };
                    var files = new List<PanFileEntry>
                    {
                        new PanFileEntry
                        {
                            Fid = "f1", Name = "a.mkv", Size = 123456,
                            Token = "TK-OLD", Md5 = "md5-a",
                            RelativePath = "电影/a.mkv",
                        },
                    };

                    var links = uc.GetShareDownloadLinksAsync(shareRef, files)
                        .GetAwaiter().GetResult();
                    Check("ucfallback.link_ok", links != null && links.Count == 1
                        && links[0].DownloadUrl.StartsWith("https://cdn.uc.test/a.mkv")
                        && links[0].Fid == "f1" && links[0].Md5 == "md5-a",
                        links == null ? "null" : "count=" + links.Count);

                    var reqs = server.Requests;
                    Check("ucfallback.paired_download",
                        reqs.Exists(r => r.Path.Contains("/file/download")
                            && (r.Body ?? "").Contains("\"stoken\":\"ST-2\"")
                            && (r.Body ?? "").Contains("\"TK-2\"")));
                    Check("ucfallback.detail_same_stoken",
                        reqs.Exists(r => r.Path.Contains("/share/sharepage/v2/detail")
                            && (r.Body ?? "").Contains("\"stoken\":\"ST-2\"")
                            && (r.Body ?? "").Contains("\"pdir_fid\":\"d1\"")));
                }
            }
            finally
            {
                UcDriveClient.DiagSink = oldSink;
            }

            string joined;
            lock (diag) joined = string.Join("\n", diag);
            Check("ucfallback.diag_has_code", joined.Contains("code=14001"), joined);
            Check("ucfallback.diag_no_secret",
                !joined.Contains("TK-2") && !joined.Contains("ST-2")
                && !joined.Contains("abcdef123456"), joined);
        }

        private static void TestUcShareLink412()
        {
            using (var server = NewUcShareMock(download412: true))
            using (var uc = new UcDriveClient("__pus=p; __puus=u", server.BaseUrl))
            {
                var shareRef = new PanShareRef
                {
                    Kind = PanKind.Uc, ShareId = "SHARE1", Passcode = "", StartFid = "0",
                };
                var files = new List<PanFileEntry>
                {
                    new PanFileEntry
                    {
                        Fid = "f1", Name = "a.mkv", Size = 1,
                        Token = "TK-OLD", RelativePath = "电影/a.mkv",
                    },
                };

                var ex = ExpectApiException("uc412.throws",
                    () => uc.GetShareDownloadLinksAsync(shareRef, files)
                        .GetAwaiter().GetResult());
                Check("uc412.http_status_preserved",
                    ex != null && ex.HttpStatus == 412 && ex.Message.Contains("412"),
                    ex?.Message);
                Check("uc412.no_body_leak",
                    ex != null && !ex.Message.Contains("SECRETHTML"), ex?.Message);
            }
        }
    }
}
