// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 0.0.6 下载引擎迁移回归：默认取流从旧版兼容层换成
// HttpClient/SocketsHttpHandler 连接池后，用本地回环 Range 服务
// 覆盖 transport / 探测 / 引擎三级行为。全部假数据、只连 127.0.0.1，
// 时序断言一律宽松下界，防 CI 抖动 flaky。

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.Web;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Storage;
using GeZi.DownloadEngine.Transport;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        // ── 本地 Range 测试服务 ─────────────────────────────────────
        // MockHttpServer 是单线程、只回 200 文本的契约测试服务，
        // 撑不起并发分片/二进制/慢速滴流，这里单独写一个：
        // 线程-per-连接、keep-alive 循环、Range/状态码/滴流可编程，
        // 并记录每个请求与最大并发，供断言服务端实际收到的 Range。
        private sealed class DlTestServer : IDisposable
        {
            internal sealed class Req
            {
                public string Method;
                public string Path;
                public Dictionary<string, string> Headers =
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                public bool HasRange;
                public long RangeStart = -1;
                public long RangeEnd = -1;

                public string Header(string name)
                {
                    string v;
                    return Headers.TryGetValue(name, out v) ? v : null;
                }
            }

            internal sealed class Resp
            {
                public int Status = 200;
                public byte[] Body = new byte[0];
                public List<KeyValuePair<string, string>> Headers =
                    new List<KeyValuePair<string, string>>();
                public int HeaderDelayMs;
                public int DripChunkBytes;
                public int DripDelayMs;

                public Resp WithHeader(string name, string value)
                {
                    Headers.Add(new KeyValuePair<string, string>(name, value));
                    return this;
                }
            }

            private readonly TcpListener _listener;
            private readonly Func<Req, Resp> _handler;
            private readonly List<Req> _requests = new List<Req>();
            private readonly object _lock = new object();
            private int _inFlight;
            private int _maxConcurrent;
            private long _servedBytes;
            private volatile bool _running = true;

            public int Port { get; private set; }

            public string BaseUrl
            {
                get { return "http://127.0.0.1:" + Port; }
            }

            public List<Req> Requests
            {
                get { lock (_lock) { return new List<Req>(_requests); } }
            }

            public int MaxConcurrent
            {
                get { lock (_lock) { return _maxConcurrent; } }
            }

            public void ResetMaxConcurrent()
            {
                lock (_lock) { _maxConcurrent = 0; }
            }

            public long ServedBytes
            {
                get { lock (_lock) { return _servedBytes; } }
            }

            public DlTestServer(Func<Req, Resp> handler)
            {
                _handler = handler;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                var thread = new Thread(AcceptLoop) { IsBackground = true, Name = "dl-test-server" };
                thread.Start();
            }

            private void AcceptLoop()
            {
                while (_running)
                {
                    TcpClient client;
                    try { client = _listener.AcceptTcpClient(); }
                    catch { return; }
                    ThreadPool.QueueUserWorkItem(_ => HandleConnection(client));
                }
            }

            private void HandleConnection(TcpClient client)
            {
                try
                {
                    using (client)
                    using (NetworkStream stream = client.GetStream())
                    {
                        while (_running)
                        {
                            Req req = ReadRequest(stream);
                            if (req == null) return;
                            lock (_lock)
                            {
                                _requests.Add(req);
                                _inFlight++;
                                if (_inFlight > _maxConcurrent)
                                    _maxConcurrent = _inFlight;
                            }
                            try
                            {
                                Resp resp = _handler(req) ?? new Resp();
                                if (resp.HeaderDelayMs > 0)
                                    Thread.Sleep(resp.HeaderDelayMs);
                                WriteResponse(stream, resp);
                                lock (_lock) { _servedBytes += resp.Body.Length; }
                            }
                            finally
                            {
                                lock (_lock) { _inFlight--; }
                            }
                            string conn = req.Header("Connection");
                            if (conn != null && conn.IndexOf("close",
                                StringComparison.OrdinalIgnoreCase) >= 0)
                                return;
                        }
                    }
                }
                catch
                {
                    // 客户端取消/超时后关连接是常态，单连接出错不影响后续。
                }
            }

            private static Req ReadRequest(NetworkStream stream)
            {
                var head = new MemoryStream();
                int match = 0;
                while (match < 4)
                {
                    int b = stream.ReadByte();
                    if (b < 0) return null;
                    head.WriteByte((byte)b);
                    if (head.Length > 65536) return null;
                    if ((b == '\r' && (match == 0 || match == 2))
                        || (b == '\n' && (match == 1 || match == 3)))
                        match++;
                    else
                        match = 0;
                }

                string[] lines = Encoding.UTF8.GetString(head.ToArray())
                    .Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return null;
                string[] first = lines[0].Split(' ');
                if (first.Length < 2) return null;

                var req = new Req { Method = first[0], Path = first[1] };
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0) continue;
                    req.Headers[lines[i].Substring(0, colon).Trim()] =
                        lines[i].Substring(colon + 1).Trim();
                }

                string range = req.Header("Range");
                if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes="))
                {
                    req.HasRange = true;
                    string[] parts = range.Substring(6).Split('-');
                    long v;
                    if (parts.Length > 0 && long.TryParse(parts[0], out v))
                        req.RangeStart = v;
                    if (parts.Length > 1 && long.TryParse(parts[1], out v))
                        req.RangeEnd = v;
                }
                return req;
            }

            private static void WriteResponse(NetworkStream stream, Resp resp)
            {
                string reason;
                switch (resp.Status)
                {
                    case 200: reason = "OK"; break;
                    case 206: reason = "Partial Content"; break;
                    case 302: reason = "Found"; break;
                    case 403: reason = "Forbidden"; break;
                    case 404: reason = "Not Found"; break;
                    case 416: reason = "Range Not Satisfiable"; break;
                    case 503: reason = "Service Unavailable"; break;
                    default: reason = "Status"; break;
                }
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 ").Append(resp.Status).Append(' ').Append(reason).Append("\r\n");
                sb.Append("Content-Length: ").Append(resp.Body.Length).Append("\r\n");
                foreach (var h in resp.Headers)
                    sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
                sb.Append("\r\n");
                byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
                stream.Write(head, 0, head.Length);

                if (resp.DripChunkBytes > 0 && resp.DripDelayMs > 0)
                {
                    int offset = 0;
                    while (offset < resp.Body.Length)
                    {
                        int n = Math.Min(resp.DripChunkBytes, resp.Body.Length - offset);
                        stream.Write(resp.Body, offset, n);
                        stream.Flush();
                        offset += n;
                        if (offset < resp.Body.Length)
                            Thread.Sleep(resp.DripDelayMs);
                    }
                }
                else if (resp.Body.Length > 0)
                {
                    stream.Write(resp.Body, 0, resp.Body.Length);
                }
                stream.Flush();
            }

            public void Dispose()
            {
                _running = false;
                try { _listener.Stop(); } catch { }
            }
        }

        /// <summary>标准文件响应：认 Range 回 206，不认回 200 全文。</summary>
        private static DlTestServer.Resp DlServeFile(DlTestServer.Req req, byte[] data, string etag)
        {
            var resp = new DlTestServer.Resp();
            resp.WithHeader("Accept-Ranges", "bytes");
            if (!string.IsNullOrEmpty(etag))
                resp.WithHeader("ETag", etag);
            resp.WithHeader("Last-Modified", "Wed, 21 Oct 2015 07:28:00 GMT");

            if (req.HasRange && req.RangeStart >= 0 && req.RangeStart < data.Length)
            {
                long end = req.RangeEnd >= req.RangeStart
                    ? Math.Min(req.RangeEnd, data.Length - 1)
                    : data.Length - 1;
                int len = (int)(end - req.RangeStart + 1);
                resp.Status = 206;
                resp.Body = new byte[len];
                Array.Copy(data, req.RangeStart, resp.Body, 0, len);
                resp.WithHeader("Content-Range",
                    "bytes " + req.RangeStart + "-" + end + "/" + data.Length);
            }
            else
            {
                resp.Status = 200;
                resp.Body = data;
            }
            return resp;
        }

        private static byte[] DlData(int length, int seed)
        {
            var data = new byte[length];
            new Random(seed).NextBytes(data);
            return data;
        }

        private static string DlHash(byte[] data)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "");
        }

        private static string DlHashFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
        }

        private static byte[] DlReadAll(Stream stream)
        {
            using (var ms = new MemoryStream())
            {
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static DownloadConfiguration DlCfg(int chunks, int parallel)
        {
            var cfg = new DownloadConfiguration
            {
                ParallelDownload = true,
                ChunkCount = chunks,
                ParallelCount = parallel,
                BufferBlockSize = 64 * 1024,
                Timeout = 15000,
                EnableMoovFirst = false,
                MaxSpeedReconnects = 0,
                CheckDiskSizeBeforeDownload = false,
                StorageMode = StorageMode.Shared,
                // 与 FusionDownloader 一致：不注入就是 NullResumeStore，
                // 续传状态不落盘（引擎默认不假设宿主想要文件续传）。
                ResumeStore = FileResumeStore.Instance,
            };
            cfg.RequestConfiguration.Timeout = 15000;
            return cfg;
        }

        /// <summary>
        /// 引擎级下载（带总超时，防回归把自测挂死）。
        /// 走 DownloadPackage 入口与 FusionDownloader 一致 ——
        /// bezzad 的 (url, fileName) 入口会先删已有文件，续传无从谈起。
        /// </summary>
        private static void DlDownload(string url, string dest, DownloadConfiguration cfg)
        {
            using (var svc = new DownloadService(cfg))
            {
                Task task = svc.DownloadFileTaskAsync(
                    new DownloadPackage { FileName = dest }, url);
                if (!task.Wait(TimeSpan.FromSeconds(60)))
                    throw new TimeoutException("引擎下载 60 秒未完成: " + dest);
                task.GetAwaiter().GetResult();
            }
        }

        // ── transport 级 ────────────────────────────────────────────

        private static void TestDlTransportBasic()
        {
            byte[] data = DlData(300000, 11);
            using (var server = new DlTestServer(req => DlServeFile(req, data, "\"etag-strong\"")))
            {
                int baseline = ConnectionCounter.Active;
                using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                    new ChunkRequest { Url = server.BaseUrl + "/file.bin", Start = 0, End = -1 },
                    CancellationToken.None).GetAwaiter().GetResult())
                {
                    Check("dl.transport.full_status", resp.StatusCode == 200,
                        "status=" + resp.StatusCode);
                    Check("dl.transport.counter_open", ConnectionCounter.Active == baseline + 1,
                        "active=" + ConnectionCounter.Active + " baseline=" + baseline);
                    byte[] got = DlReadAll(resp.Stream);
                    Check("dl.transport.full_hash", DlHash(got) == DlHash(data),
                        "len=" + got.Length);
                    Check("dl.transport.etag_strong", resp.ETag == "\"etag-strong\"",
                        "etag=" + resp.ETag);
                    Check("dl.transport.last_modified", !string.IsNullOrEmpty(resp.LastModified),
                        "lm=" + resp.LastModified);
                }
                Check("dl.transport.counter_paired", ConnectionCounter.Active == baseline,
                    "active=" + ConnectionCounter.Active + " baseline=" + baseline);

                using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                    new ChunkRequest { Url = server.BaseUrl + "/file.bin", Start = 1000, End = 1999 },
                    CancellationToken.None).GetAwaiter().GetResult())
                {
                    byte[] got = DlReadAll(resp.Stream);
                    var slice = new byte[1000];
                    Array.Copy(data, 1000, slice, 0, 1000);
                    Check("dl.transport.range_206", resp.StatusCode == 206
                        && resp.ContentRangeStart == 1000
                        && resp.ContentRangeTotal == data.Length
                        && DlHash(got) == DlHash(slice),
                        "status=" + resp.StatusCode + " start=" + resp.ContentRangeStart
                        + " total=" + resp.ContentRangeTotal);
                }
            }

            // 弱 ETag 必须被丢弃（不能用于 If-Range）
            using (var server = new DlTestServer(req => DlServeFile(req, data, "W/\"weak\"")))
            using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                new ChunkRequest { Url = server.BaseUrl + "/file.bin", Start = 0, End = 99 },
                CancellationToken.None).GetAwaiter().GetResult())
            {
                DlReadAll(resp.Stream);
                Check("dl.transport.etag_weak_dropped", resp.ETag == null,
                    "etag=" + resp.ETag);
            }
        }

        private static void TestDlTransportHeadersStatus()
        {
            byte[] data = DlData(50000, 12);
            using (var server = new DlTestServer(req =>
            {
                if (req.Path == "/missing") return new DlTestServer.Resp { Status = 404 };
                if (req.Path == "/forbidden") return new DlTestServer.Resp { Status = 403 };
                if (req.Path == "/redir")
                    return new DlTestServer.Resp { Status = 302 }.WithHeader("Location", "/file.bin");
                return DlServeFile(req, data, "\"e\"");
            }))
            {
                var extra = new Dictionary<string, string>
                {
                    { "Host", "evil.example" },
                    { "Range", "bytes=5-6" },
                    { "Content-Length", "999" },
                    { "If-Range", "\"should-not-send\"" },
                    { "X-Test", "ok" },
                };
                using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                    new ChunkRequest
                    {
                        Url = server.BaseUrl + "/file.bin",
                        Start = 10,
                        End = 19,
                        UserAgent = "DlTest/1.0",
                        Referer = "http://referer.example/",
                        Cookie = "a=1",
                        Origin = "http://origin.example",
                        ExtraHeaders = extra,
                    }, CancellationToken.None).GetAwaiter().GetResult())
                {
                    DlReadAll(resp.Stream);
                }
                var seen = server.Requests[server.Requests.Count - 1];
                Check("dl.headers.range_ours", seen.Header("Range") == "bytes=10-19",
                    "range=" + seen.Header("Range"));
                Check("dl.headers.host_real",
                    (seen.Header("Host") ?? "").StartsWith("127.0.0.1"),
                    "host=" + seen.Header("Host"));
                Check("dl.headers.extra_kept", seen.Header("X-Test") == "ok");
                Check("dl.headers.ifrange_filtered", seen.Header("If-Range") == null,
                    "if-range=" + seen.Header("If-Range"));
                Check("dl.headers.identity",
                    seen.Header("User-Agent") == "DlTest/1.0"
                    && seen.Header("Referer") == "http://referer.example/"
                    && seen.Header("Cookie") == "a=1"
                    && seen.Header("Origin") == "http://origin.example");

                // 状态码原样返回、不抛异常 —— 换链分支靠这个才走得到
                using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                    new ChunkRequest { Url = server.BaseUrl + "/missing", Start = 0, End = 99 },
                    CancellationToken.None).GetAwaiter().GetResult())
                {
                    DlReadAll(resp.Stream);
                    Check("dl.status.404_returned", resp.StatusCode == 404,
                        "status=" + resp.StatusCode);
                }
                using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                    new ChunkRequest { Url = server.BaseUrl + "/forbidden", Start = 0, End = 99 },
                    CancellationToken.None).GetAwaiter().GetResult())
                {
                    DlReadAll(resp.Stream);
                    Check("dl.status.403_returned", resp.StatusCode == 403,
                        "status=" + resp.StatusCode);
                }

                using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                    new ChunkRequest { Url = server.BaseUrl + "/redir", Start = 0, End = -1 },
                    CancellationToken.None).GetAwaiter().GetResult())
                {
                    byte[] got = DlReadAll(resp.Stream);
                    Check("dl.transport.redirect_followed",
                        resp.StatusCode == 200 && DlHash(got) == DlHash(data),
                        "status=" + resp.StatusCode);
                }
            }
        }

        private static void TestDlTransportPoolLimit()
        {
            byte[] data = DlData(4096, 13);
            using (var server = new DlTestServer(req =>
            {
                var resp = DlServeFile(req, data, null);
                resp.HeaderDelayMs = 350;
                return resp;
            }))
            {
                Func<int, int, Task> burst = async (count, limit) =>
                {
                    var tasks = new List<Task>();
                    for (int i = 0; i < count; i++)
                    {
                        tasks.Add(Task.Run(async () =>
                        {
                            using (ChunkResponse resp = await HttpChunkTransport.Instance.OpenAsync(
                                new ChunkRequest
                                {
                                    Url = server.BaseUrl + "/file.bin",
                                    Start = 0,
                                    End = -1,
                                    PoolKey = "dltest-limit",
                                    ConnectionLimit = limit,
                                }, CancellationToken.None).ConfigureAwait(false))
                            {
                                DlReadAll(resp.Stream);
                            }
                        }));
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                };

                // 上限 2：4 个并发请求在服务端最多同时看到 2 个
                burst(4, 2).GetAwaiter().GetResult();
                Check("dl.pool.limit_caps", server.MaxConcurrent <= 2,
                    "max=" + server.MaxConcurrent);

                // 上限涨到 8（只增不减、重建池）：6 个并发能真正并行
                server.ResetMaxConcurrent();
                burst(6, 8).GetAwaiter().GetResult();
                Check("dl.pool.limit_grows", server.MaxConcurrent >= 4,
                    "max=" + server.MaxConcurrent);
            }
        }

        private static void TestDlTransportTimeout()
        {
            byte[] data = DlData(4096, 14);
            using (var server = new DlTestServer(req =>
            {
                var resp = DlServeFile(req, data, null);
                resp.HeaderDelayMs = 2000;
                return resp;
            }))
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Exception caught = null;
                try
                {
                    HttpChunkTransport.Instance.OpenAsync(
                        new ChunkRequest
                        {
                            Url = server.BaseUrl + "/slow.bin",
                            Start = 0,
                            End = -1,
                            TimeoutMs = 300,
                        }, CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex) { caught = ex; }
                sw.Stop();
                Check("dl.transport.header_timeout",
                    caught is System.Net.Http.HttpRequestException
                    && sw.ElapsedMilliseconds < 1500,
                    "ex=" + (caught == null ? "null" : caught.GetType().Name)
                    + " elapsed=" + sw.ElapsedMilliseconds);
            }
        }

        // ── 探测路径 ────────────────────────────────────────────────

        private static void TestDlProbe()
        {
            byte[] data = DlData(200000, 15);
            using (var server = new DlTestServer(req =>
            {
                if (req.Path == "/redir")
                    return new DlTestServer.Resp { Status = 302 }.WithHeader("Location", "/file.bin");
                if (req.Path == "/named")
                    return DlServeFile(req, data, "\"probe-etag\"")
                        .WithHeader("Content-Disposition", "attachment; filename=\"report.bin\"");
                return DlServeFile(req, data, "\"probe-etag\"");
            }))
            {
                var cfg = new RequestConfiguration { Timeout = 5000 };
                var req = new Request(server.BaseUrl + "/redir", cfg);
                long size = req.GetFileSize().GetAwaiter().GetResult();
                Check("dl.probe.size_via_range", size == data.Length, "size=" + size);
                Check("dl.probe.redirect_address",
                    req.Address.AbsolutePath == "/file.bin",
                    "addr=" + req.Address);
                Check("dl.probe.supports_range",
                    req.IsSupportDownloadInRange().GetAwaiter().GetResult());
                Check("dl.probe.cached_validator",
                    req.GetCachedValidator() == "\"probe-etag\"",
                    "validator=" + req.GetCachedValidator());

                var named = new Request(server.BaseUrl + "/named",
                    new RequestConfiguration { Timeout = 5000 });
                string fileName = named.GetFileName().GetAwaiter().GetResult();
                Check("dl.probe.filename_disposition", fileName == "report.bin",
                    "name=" + fileName);
            }

            // 416 → 去掉 Range 重探，靠 Content-Length 判大小
            using (var server = new DlTestServer(req =>
            {
                if (req.HasRange)
                {
                    return new DlTestServer.Resp { Status = 416 }
                        .WithHeader("Content-Range", "bytes */" + data.Length);
                }
                var resp = new DlTestServer.Resp { Status = 200, Body = data };
                resp.WithHeader("Accept-Ranges", "bytes");
                return resp;
            }))
            {
                var req = new Request(server.BaseUrl + "/file.bin",
                    new RequestConfiguration { Timeout = 5000 });
                long size = req.GetFileSize().GetAwaiter().GetResult();
                var seen = server.Requests;
                Check("dl.probe.416_reprobe", size == data.Length
                    && seen.Count >= 2 && seen[0].HasRange && !seen[1].HasRange,
                    "size=" + size + " requests=" + seen.Count);
            }

            // 非 2xx 抛带状态码的 HttpRequestException（调用方分类换链靠它）
            using (var server = new DlTestServer(req =>
                new DlTestServer.Resp { Status = 403 }))
            {
                var req = new Request(server.BaseUrl + "/file.bin",
                    new RequestConfiguration { Timeout = 5000 });
                Exception caught = null;
                try { req.GetFileSize().GetAwaiter().GetResult(); }
                catch (Exception ex) { caught = ex; }
                var hre = caught as System.Net.Http.HttpRequestException;
                Check("dl.probe.403_throws_http", hre != null
                    && hre.StatusCode == HttpStatusCode.Forbidden
                    && hre.Message.IndexOf("HTTP 403", StringComparison.Ordinal) >= 0,
                    "ex=" + (caught == null ? "null" : caught.GetType().Name + " " + caught.Message));
            }
        }

        // ── 引擎级 ──────────────────────────────────────────────────

        private static void TestDlEngineSingleMulti()
        {
            string dir = Path.Combine(_tmp, "dl-single-multi");
            Directory.CreateDirectory(dir);

            byte[] single = DlData(400000, 21);
            using (var server = new DlTestServer(req => DlServeFile(req, single, "\"s\"")))
            {
                string dest = Path.Combine(dir, "single.bin");
                DlDownload(server.BaseUrl + "/file.bin", dest, DlCfg(1, 1));
                Check("dl.engine.single_hash", DlHashFile(dest) == DlHash(single));
                Check("dl.engine.resume_cleared",
                    !File.Exists(dest + ".geziresume"));
            }

            byte[] multi = DlData(4 * 1024 * 1024, 22);
            using (var server = new DlTestServer(req =>
            {
                var resp = DlServeFile(req, multi, "\"m\"");
                resp.HeaderDelayMs = 30;
                return resp;
            }))
            {
                string dest = Path.Combine(dir, "multi.bin");
                DlDownload(server.BaseUrl + "/file.bin", dest, DlCfg(8, 4));
                Check("dl.engine.multi_hash", DlHashFile(dest) == DlHash(multi));

                var starts = new HashSet<long>();
                foreach (var r in server.Requests)
                {
                    if (r.HasRange && !(r.RangeStart == 0 && r.RangeEnd == 0))
                        starts.Add(r.RangeStart);
                }
                Check("dl.engine.multi_ranges", starts.Count >= 8,
                    "distinctStarts=" + starts.Count);
                Check("dl.engine.multi_concurrent", server.MaxConcurrent >= 2,
                    "max=" + server.MaxConcurrent);
            }
        }

        private static void TestDlEngineIgnoreRange()
        {
            string dir = Path.Combine(_tmp, "dl-ignore-range");
            Directory.CreateDirectory(dir);
            byte[] data = DlData(1024 * 1024, 23);

            // 服务端完全忽略 Range：探测就判不支持 → 降级单连接整文件下完
            using (var server = new DlTestServer(req =>
            {
                var resp = new DlTestServer.Resp { Status = 200, Body = data };
                resp.WithHeader("Accept-Ranges", "none");
                resp.WithHeader("ETag", "\"ig\"");
                return resp;
            }))
            {
                string dest = Path.Combine(dir, "downgrade.bin");
                DlDownload(server.BaseUrl + "/file.bin", dest, DlCfg(4, 2));
                Check("dl.engine.ignore_range_downgrade",
                    DlHashFile(dest) == DlHash(data));
            }

            // 偶发忽略 Range（前 2 次分片请求回 200）：容忍闸内重试后下完
            int ignored = 0;
            using (var server = new DlTestServer(req =>
            {
                bool isProbe = req.HasRange && req.RangeStart == 0 && req.RangeEnd == 0;
                if (req.HasRange && !isProbe
                    && Interlocked.Increment(ref ignored) <= 2)
                {
                    var resp = new DlTestServer.Resp { Status = 200, Body = data };
                    resp.WithHeader("ETag", "\"ig2\"");
                    return resp;
                }
                return DlServeFile(req, data, "\"ig2\"");
            }))
            {
                string dest = Path.Combine(dir, "tolerance.bin");
                DownloadConfiguration cfg = DlCfg(4, 2);
                cfg.RangeDowngrade = new RangeDowngradeGate();
                DlDownload(server.BaseUrl + "/file.bin", dest, cfg);
                Check("dl.engine.ignore_range_tolerance",
                    DlHashFile(dest) == DlHash(data) && ignored >= 2,
                    "ignored=" + ignored);
            }
        }

        private static void TestDlEngineLinkRefresh()
        {
            string dir = Path.Combine(_tmp, "dl-link-refresh");
            Directory.CreateDirectory(dir);
            byte[] data = DlData(600000, 24);

            using (var server = new DlTestServer(req =>
            {
                bool isProbe = req.HasRange && req.RangeStart == 0 && req.RangeEnd == 0;
                if (req.Path == "/old" && !isProbe)
                    return new DlTestServer.Resp { Status = 403 };
                return DlServeFile(req, data, "\"lr\"");
            }))
            {
                int refreshCalls = 0;
                DownloadConfiguration cfg = DlCfg(2, 1);
                cfg.LinkRefresher = _ =>
                {
                    Interlocked.Increment(ref refreshCalls);
                    return Task.FromResult(server.BaseUrl + "/new");
                };
                string dest = Path.Combine(dir, "refresh.bin");
                DlDownload(server.BaseUrl + "/old", dest, cfg);

                bool sawNew = false;
                foreach (var r in server.Requests)
                    if (r.Path == "/new" && r.HasRange && r.RangeEnd > 0)
                        sawNew = true;
                Check("dl.engine.link_refresh_403",
                    DlHashFile(dest) == DlHash(data) && refreshCalls >= 1 && sawNew,
                    "refreshCalls=" + refreshCalls + " sawNew=" + sawNew);
            }
        }

        private static void TestDlEngineRateLimit()
        {
            string dir = Path.Combine(_tmp, "dl-rate");
            Directory.CreateDirectory(dir);
            byte[] data = DlData(512 * 1024, 25);

            using (var server = new DlTestServer(req => DlServeFile(req, data, "\"rl\"")))
            {
                DownloadConfiguration cfg = DlCfg(1, 1);
                cfg.MaximumBytesPerSecond = 128 * 1024;
                DownloadConfiguration.SetGlobalRateLimit(128 * 1024);
                try
                {
                    string dest = Path.Combine(dir, "rate.bin");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    DlDownload(server.BaseUrl + "/file.bin", dest, cfg);
                    sw.Stop();
                    // 512KB @128KB/s 理论约 4 秒（突发额度 1.5 秒抵扣后约 2.5 秒），
                    // 下界取 1.8 秒防抖动；上限防限速把下载拖死。
                    Check("dl.engine.rate_limit",
                        DlHashFile(dest) == DlHash(data)
                        && sw.ElapsedMilliseconds >= 1800
                        && sw.ElapsedMilliseconds < 20000,
                        "elapsed=" + sw.ElapsedMilliseconds);
                }
                finally
                {
                    DownloadConfiguration.SetGlobalRateLimit(0);
                }
            }
        }

        private static void TestDlEnginePauseResume()
        {
            string dir = Path.Combine(_tmp, "dl-pause");
            Directory.CreateDirectory(dir);
            byte[] data = DlData(512 * 1024, 26);

            using (var server = new DlTestServer(req =>
            {
                var resp = DlServeFile(req, data, "\"pz\"");
                resp.DripChunkBytes = 16 * 1024;
                resp.DripDelayMs = 40;
                return resp;
            }))
            {
                string dest = Path.Combine(dir, "pause.bin");
                using (var svc = new DownloadService(DlCfg(1, 1)))
                {
                    Task task = svc.DownloadFileTaskAsync(
                        new DownloadPackage { FileName = dest }, server.BaseUrl + "/file.bin");
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (svc.Package.ReceivedBytesSize <= 0 && DateTime.UtcNow < deadline)
                        Thread.Sleep(20);
                    Check("dl.engine.pause_started", svc.Package.ReceivedBytesSize > 0,
                        "received=" + svc.Package.ReceivedBytesSize);

                    svc.Pause();
                    Thread.Sleep(400);
                    long settled = svc.Package.ReceivedBytesSize;
                    Thread.Sleep(600);
                    Check("dl.engine.pause_holds",
                        svc.IsPaused && !task.IsCompleted
                        && svc.Package.ReceivedBytesSize == settled,
                        "settled=" + settled + " now=" + svc.Package.ReceivedBytesSize);

                    svc.Resume();
                    bool done = task.Wait(TimeSpan.FromSeconds(30));
                    if (done) task.GetAwaiter().GetResult();
                    Check("dl.engine.resume_completes",
                        done && DlHashFile(dest) == DlHash(data));
                }
            }
        }

        private static void TestDlEngineInterruptResume()
        {
            string dir = Path.Combine(_tmp, "dl-interrupt");
            Directory.CreateDirectory(dir);
            byte[] data = DlData(1024 * 1024, 27);
            string dest = Path.Combine(dir, "interrupt.bin");

            using (var server = new DlTestServer(req =>
            {
                var resp = DlServeFile(req, data, "\"ir\"");
                resp.DripChunkBytes = 16 * 1024;
                resp.DripDelayMs = 25;
                return resp;
            }))
            {
                DownloadConfiguration cfg = DlCfg(4, 2);
                cfg.ResumeSaveIntervalMs = 100;
                // 写合并批调小：续传安全余量按批大小摊（默认 16MB 批会把
                // 1MB 文件的半片进度全退掉重下，那是引擎既有保守策略；
                // 这里要验的是「只补缺失段」，用小批让余量落在 64KB 下限）。
                cfg.BatchMaxBytes = 128 * 1024;
                using (var svc = new DownloadService(cfg))
                using (var cts = new CancellationTokenSource())
                {
                    Task task = svc.DownloadFileTaskAsync(
                        new DownloadPackage { FileName = dest },
                        server.BaseUrl + "/file.bin", cts.Token);
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (svc.Package.ReceivedBytesSize < 300000
                        && !task.IsCompleted && DateTime.UtcNow < deadline)
                        Thread.Sleep(20);
                    cts.Cancel();
                    try { task.Wait(TimeSpan.FromSeconds(15)); }
                    catch { /* 取消后任务以异常收尾是预期 */ }
                }
                string savedState = File.Exists(dest + ".geziresume")
                    ? File.ReadAllText(dest + ".geziresume").Replace("\n", ";")
                    : "missing";
                long destLen = File.Exists(dest) ? new FileInfo(dest).Length : -1;
                Check("dl.engine.interrupt_resume_saved",
                    File.Exists(dest + ".geziresume"),
                    "destLen=" + destLen + " state=" + savedState);

                int requestsBefore = server.Requests.Count;
                long servedBefore = server.ServedBytes;
                DownloadConfiguration cfg2 = DlCfg(4, 2);
                cfg2.BatchMaxBytes = 128 * 1024;
                DlDownload(server.BaseUrl + "/file.bin", dest, cfg2);

                long servedSecond = server.ServedBytes - servedBefore;
                bool sawOffsetStart = false;
                var all = server.Requests;
                for (int i = requestsBefore; i < all.Count; i++)
                {
                    if (all[i].HasRange && all[i].RangeStart > 0)
                        sawOffsetStart = true;
                }
                Check("dl.engine.resume_only_missing",
                    DlHashFile(dest) == DlHash(data)
                    && sawOffsetStart
                    && servedSecond < data.Length,
                    "servedSecond=" + servedSecond + " total=" + data.Length
                    + " destLen=" + destLen + " state=" + savedState);
            }
        }

        private static void TestDlEngineOldResume()
        {
            string dir = Path.Combine(_tmp, "dl-old-resume");
            Directory.CreateDirectory(dir);
            byte[] data = DlData(1024 * 1024, 28);
            string dest = Path.Combine(dir, "old.bin");

            // 手工构造旧格式 .geziresume：无 crc / validator / sourcekey /
            // diag / saved 行，只有 magic + total + chunk 三元组。
            var partial = new byte[data.Length];
            // 文件内容必须与续传记录一致：前两片全下完 + 第三片已下 131072。
            // 0.0.11 前首个未完成片整片重下，夹具少写这段也测不出来；
            // 现在只退安全余量补缺失段，记录说下了的字节文件里必须真有。
            Array.Copy(data, partial, 524288 + 131072);
            File.WriteAllBytes(dest, partial);
            File.WriteAllText(dest + ".geziresume",
                "GZRESUME 1\n"
                + "total 1048576\n"
                + "chunk 0 262143 262144\n"
                + "chunk 262144 524287 262144\n"
                + "chunk 524288 786431 131072\n"
                + "chunk 786432 1048575 0\n");

            ResumeState state = FileResumeStore.Instance
                .LoadAsync(dest, CancellationToken.None).GetAwaiter().GetResult();
            Check("dl.resume.old_format_parsed",
                state != null && state.TotalBytes == data.Length
                && state.Chunks.Length == 4,
                state == null ? "state=null" : "chunks=" + state.Chunks.Length);

            using (var server = new DlTestServer(req => DlServeFile(req, data, "\"old\"")))
            {
                DlDownload(server.BaseUrl + "/file.bin", dest, DlCfg(4, 2));
                bool startsOk = true;
                foreach (var r in server.Requests)
                {
                    bool isProbe = r.HasRange && r.RangeStart == 0 && r.RangeEnd == 0;
                    if (r.HasRange && !isProbe && r.RangeStart < 524288)
                        startsOk = false;
                }
                var startList = new List<string>();
                foreach (var r in server.Requests)
                    startList.Add(r.HasRange ? r.RangeStart + "-" + r.RangeEnd : "norange");
                Check("dl.resume.old_format_continues",
                    DlHashFile(dest) == DlHash(data) && startsOk,
                    "startsOk=" + startsOk + " ranges=" + string.Join(",", startList));
            }
        }

        // ── JsonSafe：size:null 真机 bug 回归 ────────────────────────
        // JsonElement.TryGetInt64 对非 Number 值直接抛 InvalidOperationException，
        // 夸克子文件夹 .img 条目 size 为 null 时 drive/download 当场报错。
        private static void TestJsonSafeNullFields()
        {
            using (var doc = JsonDocument.Parse(
                "{\"fid\":\"f1\",\"name\":\"a.img\",\"size\":null,"
                + "\"updated_at\":null,\"isDir\":false,\"chunkCount\":null}"))
            {
                var root = doc.RootElement;
                Check("jsonsafe.size_null_zero", JsonSafe.GetInt64(root, "size") == 0);
                Check("jsonsafe.timestamp_null_zero",
                    JsonSafe.GetInt64(root, "updated_at") == 0);
                Check("jsonsafe.missing_zero", JsonSafe.GetInt64(root, "nope") == 0);
                Check("jsonsafe.chunkcount_null_fallback",
                    JsonSafe.GetInt32(root, "chunkCount", 7) == 7);
                Check("jsonsafe.name_kept", JsonSafe.GetString(root, "name") == "a.img");
                Check("jsonsafe.isdir_false", !JsonSafe.GetBool(root, "isDir"));
            }

            using (var doc = JsonDocument.Parse(
                "{\"fid\":123,\"name\":null,\"size\":\"12345\","
                + "\"ratio\":\"1.5\",\"isDir\":\"true\",\"chunkCount\":\"8\"}"))
            {
                var root = doc.RootElement;
                Check("jsonsafe.size_string_number",
                    JsonSafe.GetInt64(root, "size") == 12345);
                Check("jsonsafe.double_string",
                    Math.Abs(JsonSafe.GetDouble(root, "ratio") - 1.5) < 0.001);
                Check("jsonsafe.fid_numeric_string",
                    JsonSafe.GetString(root, "fid") == "123");
                Check("jsonsafe.name_null_empty", JsonSafe.GetString(root, "name") == "");
                Check("jsonsafe.isdir_string_true", JsonSafe.GetBool(root, "isDir"));
                Check("jsonsafe.chunkcount_string",
                    JsonSafe.GetInt32(root, "chunkCount", 0) == 8);
            }

            // Providers 侧：夸克响应经 PanJson 转字典后 AsLong 取 size:null
            object parsed = PanJson.Deserialize(
                "{\"data\":{\"list\":[{\"fid\":\"f\",\"file_name\":\"a.img\","
                + "\"size\":null,\"updated_at\":null}]}}");
            var list = PanJson.AsArray(PanJson.GetPath(parsed, "data", "list"));
            var entry = list != null && list.Length > 0
                ? PanJson.AsDict(list[0]) : null;
            Check("jsonsafe.provider_size_null",
                entry != null && PanJson.AsLong(PanJson.Get(entry, "size")) == 0
                && PanJson.AsLong(PanJson.Get(entry, "updated_at")) == 0);
            Check("jsonsafe.aslong_variants",
                PanJson.AsLong(null) == 0 && PanJson.AsLong("123") == 123
                && PanJson.AsLong("1.5") == 1);

            // 错误中文化：英文内部异常映射、中文业务错误透传
            Check("jsonsafe.error_english_mapped",
                ApiErrorText.Friendly(new InvalidOperationException(
                    "The requested operation requires an element of type 'Number', "
                    + "but the target element has type 'Null'."))
                == ApiErrorText.GenericMessage);
            Check("jsonsafe.error_chinese_passthrough",
                ApiErrorText.Friendly(new ArgumentException("没有选中的文件"))
                == "没有选中的文件");
        }

        // ── 代理代次 ────────────────────────────────────────────────

        private static void TestDlProxyGeneration()
        {
            byte[] data = DlData(20000, 31);
            using (var origin = new DlTestServer(req => DlServeFile(req, data, "\"px\"")))
            using (var proxy = new DlTestServer(req => DlServeFile(
                new DlTestServer.Req { HasRange = req.HasRange, RangeStart = req.RangeStart, RangeEnd = req.RangeEnd },
                data, "\"px\"")))
            {
                try
                {
                    NetworkOptions.ConfigureProxy("none", "", 0, "", "");
                    int genDirect = NetworkOptions.ProxyGeneration;

                    using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                        new ChunkRequest { Url = origin.BaseUrl + "/file.bin", Start = 0, End = -1 },
                        CancellationToken.None).GetAwaiter().GetResult())
                    {
                        DlReadAll(resp.Stream);
                    }
                    Check("dl.proxy.direct_first",
                        origin.Requests.Count == 1 && proxy.Requests.Count == 0
                        && origin.Requests[0].Path == "/file.bin");

                    // 改代理 → 代次递增 → 新请求落到新池并经代理（绝对 URI 请求行）
                    NetworkOptions.ConfigureProxy("http", "127.0.0.1", proxy.Port, "", "");
                    int genProxy = NetworkOptions.ProxyGeneration;
                    using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                        new ChunkRequest { Url = origin.BaseUrl + "/file.bin", Start = 0, End = -1 },
                        CancellationToken.None).GetAwaiter().GetResult())
                    {
                        byte[] got = DlReadAll(resp.Stream);
                        Check("dl.proxy.http_via_proxy",
                            DlHash(got) == DlHash(data)
                            && proxy.Requests.Count == 1
                            && proxy.Requests[0].Path == origin.BaseUrl + "/file.bin"
                            && origin.Requests.Count == 1,
                            "proxyPath=" + (proxy.Requests.Count > 0 ? proxy.Requests[0].Path : "none"));
                    }
                    Check("dl.proxy.generation_bumped", genProxy > genDirect,
                        "gen " + genDirect + " -> " + genProxy);

                    // 同值重复注入不递增（免得每次保存设置都打掉连接池）
                    NetworkOptions.ConfigureProxy("http", "127.0.0.1", proxy.Port, "", "");
                    Check("dl.proxy.generation_stable_same",
                        NetworkOptions.ProxyGeneration == genProxy);

                    // SOCKS5：SocketsHttpHandler 原生支持，mock 做握手后直接供文件
                    using (var socks = new DlSocksServer(data))
                    {
                        NetworkOptions.ConfigureProxy("socks5", "127.0.0.1", socks.Port, "", "");
                        using (ChunkResponse resp = HttpChunkTransport.Instance.OpenAsync(
                            new ChunkRequest { Url = origin.BaseUrl + "/file.bin", Start = 0, End = -1 },
                            CancellationToken.None).GetAwaiter().GetResult())
                        {
                            byte[] got = DlReadAll(resp.Stream);
                            Check("dl.proxy.socks5_via_proxy",
                                DlHash(got) == DlHash(data)
                                && socks.TargetPort == origin.Port,
                                "targetPort=" + socks.TargetPort + " originPort=" + origin.Port);
                        }
                    }
                }
                finally
                {
                    NetworkOptions.ConfigureProxy("none", "", 0, "", "");
                }
            }
        }

        /// <summary>极简 SOCKS5 mock：无认证握手，记录 CONNECT 目标后直接供文件。</summary>
        private sealed class DlSocksServer : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly byte[] _data;
            private volatile bool _running = true;
            public int Port { get; private set; }
            public volatile int TargetPort = -1;

            public DlSocksServer(byte[] data)
            {
                _data = data;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                var thread = new Thread(Loop) { IsBackground = true, Name = "dl-socks" };
                thread.Start();
            }

            private void Loop()
            {
                while (_running)
                {
                    TcpClient client;
                    try { client = _listener.AcceptTcpClient(); }
                    catch { return; }
                    ThreadPool.QueueUserWorkItem(_ => Handle(client));
                }
            }

            private void Handle(TcpClient client)
            {
                try
                {
                    using (client)
                    using (NetworkStream stream = client.GetStream())
                    {
                        // greeting: VER NMETHODS METHODS...
                        int ver = stream.ReadByte();
                        int nMethods = stream.ReadByte();
                        if (ver != 5 || nMethods < 0) return;
                        for (int i = 0; i < nMethods; i++) stream.ReadByte();
                        stream.Write(new byte[] { 5, 0 }, 0, 2);

                        // request: VER CMD RSV ATYP DST.ADDR DST.PORT
                        var head = new byte[4];
                        if (!ReadExact(stream, head, 4)) return;
                        if (head[1] != 1) return; // 只认 CONNECT
                        if (head[3] == 1)
                        {
                            var addr = new byte[6];
                            if (!ReadExact(stream, addr, 6)) return;
                            TargetPort = (addr[4] << 8) | addr[5];
                        }
                        else if (head[3] == 3)
                        {
                            int len = stream.ReadByte();
                            if (len < 0) return;
                            var addr = new byte[len + 2];
                            if (!ReadExact(stream, addr, addr.Length)) return;
                            TargetPort = (addr[len] << 8) | addr[len + 1];
                        }
                        else
                        {
                            return;
                        }
                        // success reply: VER REP RSV ATYP BND.ADDR BND.PORT
                        stream.Write(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, 0, 10);
                        stream.Flush();

                        // 隧道里就是普通 HTTP 请求，读掉请求头后供文件
                        int match = 0;
                        while (match < 4)
                        {
                            int b = stream.ReadByte();
                            if (b < 0) return;
                            if ((b == '\r' && (match == 0 || match == 2))
                                || (b == '\n' && (match == 1 || match == 3)))
                                match++;
                            else
                                match = 0;
                        }
                        byte[] headBytes = Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Length: " + _data.Length
                            + "\r\nETag: \"px\"\r\nConnection: close\r\n\r\n");
                        stream.Write(headBytes, 0, headBytes.Length);
                        stream.Write(_data, 0, _data.Length);
                        stream.Flush();
                    }
                }
                catch
                {
                    // mock 单连接出错不影响断言之外的事
                }
            }

            private static bool ReadExact(NetworkStream stream, byte[] buf, int count)
            {
                int read = 0;
                while (read < count)
                {
                    int n = stream.Read(buf, read, count - read);
                    if (n <= 0) return false;
                    read += n;
                }
                return true;
            }

            public void Dispose()
            {
                _running = false;
                try { _listener.Stop(); } catch { }
            }
        }
    }
}
