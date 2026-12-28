// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 0.0.7 回归：Web 层 AttachDownload 此前从未给直链请求注入
// Cookie/UA/Referer/Origin，夸克/UC 防盗链直接回 412。
// 这里断言 ApplyPanHeaders 的等价配置 + mock 服务实际收到的探测头，
// 以及任务错误中文化（412 等状态码不再甩英文原文）。全部假数据。

using System;
using System.Net;
using System.Net.Http;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.Web;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Transport;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static void TestPanDownloadHeaders()
        {
            const string fakeCookie = "__pus=fake-pus; __puus=fake-puus";

            // ── 夸克：Cookie/UA/Referer/Origin/公共头齐全 ──
            var quarkProfile = PanClientProfile.For(PanKind.Quark);
            var quarkCfg = new DownloadConfiguration();
            DownloadManager.ApplyPanHeaders(quarkCfg, PanKind.Quark, fakeCookie);
            var qr = quarkCfg.RequestConfiguration;
            Check("dlhdr.quark.cookie", qr.Headers["Cookie"] == fakeCookie);
            Check("dlhdr.quark.ua", qr.UserAgent == quarkProfile.DownloadUserAgent,
                "ua=" + qr.UserAgent);
            Check("dlhdr.quark.referer", qr.Referer == quarkProfile.Referer);
            Check("dlhdr.quark.origin", qr.Headers["Origin"] == quarkProfile.Origin);
            Check("dlhdr.quark.common_headers",
                qr.Headers["Sec-Fetch-Dest"] == "empty"
                && qr.Headers["Accept-Language"] != null);
            Check("dlhdr.quark.accept_star", qr.Accept == "*/*");
            Check("dlhdr.quark.transport_default",
                !(quarkCfg.Transport is OpenSslChunkTransport));

            // ── UC：带 Cookie + OpenSSL 通道（原生库可用时）+ Sec-Ch-Ua ──
            var ucProfile = PanClientProfile.For(PanKind.Uc);
            var ucCfg = new DownloadConfiguration();
            DownloadManager.ApplyPanHeaders(ucCfg, PanKind.Uc, fakeCookie);
            var ur = ucCfg.RequestConfiguration;
            Check("dlhdr.uc.cookie", ur.Headers["Cookie"] == fakeCookie);
            Check("dlhdr.uc.ua", ur.UserAgent == ucProfile.DownloadUserAgent);
            Check("dlhdr.uc.referer_origin",
                ur.Referer == ucProfile.Referer
                && ur.Headers["Origin"] == ucProfile.Origin);
            Check("dlhdr.uc.sec_ch_ua", ur.Headers["Sec-Ch-Ua"] != null);
            Check("dlhdr.uc.transport_openssl",
                !OpenSslChunkTransport.Instance.IsAvailable
                || ucCfg.Transport is OpenSslChunkTransport,
                "transport=" + ucCfg.Transport.GetType().Name);

            // ── 阿里/迅雷：预签名直链明确不带 Cookie（即使误传也剔除）──
            var aliCfg = new DownloadConfiguration();
            aliCfg.RequestConfiguration.Headers["Cookie"] = fakeCookie;
            DownloadManager.ApplyPanHeaders(aliCfg, PanKind.Aliyun, fakeCookie);
            var ar = aliCfg.RequestConfiguration;
            Check("dlhdr.aliyun.no_cookie", ar.Headers["Cookie"] == null);
            Check("dlhdr.aliyun.ua_referer",
                ar.UserAgent == PanClientProfile.For(PanKind.Aliyun).DownloadUserAgent
                && ar.Referer == "https://www.alipan.com/");

            var xlCfg = new DownloadConfiguration();
            DownloadManager.ApplyPanHeaders(xlCfg, PanKind.Xunlei, fakeCookie);
            var xr = xlCfg.RequestConfiguration;
            Check("dlhdr.xunlei.no_cookie", xr.Headers["Cookie"] == null);
            Check("dlhdr.xunlei.no_sec_ch_ua", xr.Headers["Sec-Ch-Ua"] == null);

            // ── 夸克无 Cookie 时不填空头（日志告警在 AttachDownload）──
            var noCookieCfg = new DownloadConfiguration();
            DownloadManager.ApplyPanHeaders(noCookieCfg, PanKind.Quark, "");
            Check("dlhdr.quark.empty_cookie_omitted",
                noCookieCfg.RequestConfiguration.Headers["Cookie"] == null);

            // ── 任务错误中文化 ──
            string e412 = ApiErrorText.DownloadError(new HttpRequestException(
                "HTTP 412 Precondition Failed", null, HttpStatusCode.PreconditionFailed));
            Check("dlerr.412_chinese",
                e412.Contains("412") && e412.Contains("直链校验未通过")
                && e412.Contains("重新登录") && !e412.Contains("Precondition"),
                e412);
            Check("dlerr.401",
                ApiErrorText.DownloadError(new HttpRequestException(
                    "HTTP 401 Unauthorized", null, HttpStatusCode.Unauthorized))
                    .Contains("重新登录"));
            Check("dlerr.403",
                ApiErrorText.DownloadError(new HttpRequestException(
                    "HTTP 403 Forbidden", null, HttpStatusCode.Forbidden))
                    .Contains("403"));
            Check("dlerr.404",
                ApiErrorText.DownloadError(new HttpRequestException(
                    "HTTP 404 Not Found", null, HttpStatusCode.NotFound))
                    .Contains("不存在"));
            Check("dlerr.416",
                ApiErrorText.DownloadError(new HttpRequestException(
                    "HTTP 416", null, (HttpStatusCode)416)).Contains("重新下载"));
            Check("dlerr.429",
                ApiErrorText.DownloadError(new HttpRequestException(
                    "HTTP 429", null, (HttpStatusCode)429)).Contains("限流"));
            Check("dlerr.503",
                ApiErrorText.DownloadError(new HttpRequestException(
                    "HTTP 503", null, HttpStatusCode.ServiceUnavailable))
                    .Contains("服务器暂时异常"));
            // 包装异常 / 只有消息字样时也能认出状态码
            Check("dlerr.wrapped",
                ApiErrorText.DownloadError(new AggregateException(
                    new HttpRequestException("HTTP 412", null,
                        HttpStatusCode.PreconditionFailed)))
                    .Contains("直链校验未通过"));
            Check("dlerr.message_only",
                ApiErrorText.DownloadError(new InvalidOperationException(
                    "Download response status of the chunk 3 was HTTP 412"))
                    .Contains("直链校验未通过"));
            // 非 HTTP：中文透传、英文兜底，不甩原文
            Check("dlerr.chinese_passthrough",
                ApiErrorText.DownloadError(new InvalidOperationException("磁盘空间不足"))
                    .Contains("磁盘空间不足"));
            Check("dlerr.english_generic",
                ApiErrorText.DownloadError(new InvalidOperationException("boom"))
                    == ApiErrorText.GenericMessage);

            try
            {
                // ── mock 服务校验探测请求实际带齐请求头 ──
                byte[] data = DlData(100000, 7);
                using (var server = new DlTestServer(req => DlServeFile(req, data, "\"hdr-etag\"")))
                {
                    var cfg = new DownloadConfiguration();
                    DownloadManager.ApplyPanHeaders(cfg, PanKind.Quark, fakeCookie);
                    cfg.RequestConfiguration.Timeout = 5000;
                    var req = new Request(server.BaseUrl + "/file.bin", cfg.RequestConfiguration);
                    long size = req.GetFileSize().GetAwaiter().GetResult();
                    var seen = server.Requests;
                    Check("dlhdr.probe.size", size == data.Length, "size=" + size);
                    Check("dlhdr.probe.request_seen", seen.Count >= 1);
                    if (seen.Count >= 1)
                    {
                        var first = seen[0];
                        Check("dlhdr.probe.cookie", first.Header("Cookie") == fakeCookie);
                        Check("dlhdr.probe.ua",
                            first.Header("User-Agent") == quarkProfile.DownloadUserAgent,
                            "ua=" + first.Header("User-Agent"));
                        Check("dlhdr.probe.referer",
                            first.Header("Referer") == quarkProfile.Referer);
                        Check("dlhdr.probe.origin",
                            first.Header("Origin") == quarkProfile.Origin);
                    }
                }
            }
            catch (Exception ex)
            {
                Check("dlhdr.probe.request_seen", false, ex.Message);
            }

        }
    }
}
