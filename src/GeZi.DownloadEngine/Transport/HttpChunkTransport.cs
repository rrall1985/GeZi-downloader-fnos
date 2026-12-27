// GeZi 鸽子下载器
// Copyright (C) 2026 GeZi contributors
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 默认取流实现：HttpClient + SocketsHttpHandler 连接池，HTTP/1.1。
// 这是绝大多数直链（夸克、阿里、迅雷）的正确选择。
//
// 0.0.6 迁移说明：此前默认通道走旧版兼容层取流（已过时 API，
// 内部其实也是 HttpClient 之上的垫片），且它对 401/403/502/503 等
// 状态码直接抛异常 —— ChunkDownloader 里「撞到过期签名就换链重试」
// 的分支在默认通道上根本走不到，换链只能靠任务级重建。现在状态码
// 原样返回给调度层，换链分支真正生效（与原版设计意图对齐，属修复）。
// 连接池、分池、代理代次、连接上限跟随并发等细节见 HttpConnectionPools。

using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Support;

namespace GeZi.DownloadEngine.Transport
{
    /// <summary>
    /// 基于 <see cref="SocketsHttpHandler"/> 连接池的取流实现（HTTP/1.1）。
    /// 类名与 <see cref="Name"/> 沿用旧版，调用方与日志口径不变。
    /// </summary>
    public sealed class HttpChunkTransport : IChunkTransport
    {
        /// <summary>共享单例（状态都在静态连接池登记表里）。</summary>
        public static readonly HttpChunkTransport Instance = new HttpChunkTransport();

        /// <inheritdoc />
        public string Name
        {
            get { return "http"; }
        }

        /// <inheritdoc />
        public async Task<ChunkResponse> OpenAsync(ChunkRequest request, CancellationToken cancel)
        {
            if (request == null) throw new ArgumentNullException("request");

            // 分池键：多直链按链分池（host#链序号），单链按 host。
            // 🚨 连接上限必须跟随调用方的真实并发数（历史上硬编码 64，
            // 导致 256 线程任务实际只有 64 条 TCP 连接在飞）。
            string poolKey = string.IsNullOrEmpty(request.PoolKey)
                ? request.Host
                : request.PoolKey;
            HttpConnectionPools.Lease lease = HttpConnectionPools.Acquire(
                poolKey, request.ConnectionLimit, request.TimeoutMs,
                allowAutoRedirect: true);

            HttpResponseMessage resp = null;
            try
            {
                var msg = new HttpRequestMessage(HttpMethod.Get, request.Url);
                msg.Version = HttpVersion.Version11;
                msg.VersionPolicy = HttpVersionPolicy.RequestVersionExact;

                if (!string.IsNullOrEmpty(request.UserAgent))
                    msg.Headers.TryAddWithoutValidation("User-Agent", request.UserAgent);
                if (!string.IsNullOrEmpty(request.Referer))
                    msg.Headers.TryAddWithoutValidation("Referer", request.Referer);
                if (!string.IsNullOrEmpty(request.Cookie))
                    msg.Headers.TryAddWithoutValidation("Cookie", request.Cookie);
                if (!string.IsNullOrEmpty(request.Origin))
                    msg.Headers.TryAddWithoutValidation("Origin", request.Origin);
                if (!string.IsNullOrEmpty(request.IfRange))
                    msg.Headers.TryAddWithoutValidation("If-Range", request.IfRange);

                if (request.ExtraHeaders != null)
                {
                    foreach (var kv in request.ExtraHeaders)
                    {
                        if (string.IsNullOrEmpty(kv.Key)) continue;
                        if (string.Equals(kv.Key, "Host", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "Range", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(kv.Key, "If-Range", StringComparison.OrdinalIgnoreCase)) continue;
                        msg.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }

                if (request.End >= request.Start)
                    msg.Headers.TryAddWithoutValidation("Range", "bytes=" + request.Start + "-" + request.End);
                else if (request.Start > 0)
                    msg.Headers.TryAddWithoutValidation("Range", "bytes=" + request.Start + "-");

                resp = await SendForHeadersAsync(lease.Client, msg,
                    request.TimeoutMs, cancel).ConfigureAwait(false);
                // 请求头在拿到响应时已经全部发出，请求对象到此就可以释放，
                // 免得高频分片请求攒一堆待回收的 HttpRequestMessage。
                msg.Dispose();

                var result = new ChunkResponse();
                result.StatusCode = (int)resp.StatusCode;

                Stream body = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);

                // 响应头解析：Content-Range / ETag / Last-Modified
                if (resp.Content.Headers.ContentRange != null)
                {
                    var cr = resp.Content.Headers.ContentRange;
                    if (cr.From.HasValue) result.ContentRangeStart = cr.From.Value;
                    if (cr.Length.HasValue) result.ContentRangeTotal = cr.Length.Value;
                }
                else
                {
                    // 强类型解析不认的奇葩格式（个别 CDN 的 Content-Range
                    // 写法不规范）退回手工解析，保住旧版取流的行为：
                    // ContentRangeStart 是 GuardChunk 防写错位的判据，
                    // 宁可多解析一次也不能让它变 -1 把校验放空。
                    ParseContentRangeFallback(resp, result);
                }

                // 弱 ETag（W/"..."）不能用于 If-Range，一律当没有，
                // 与此前 HttpClient 版取流一致（校验器那边也会再挡一层）。
                if (resp.Headers.ETag != null && !resp.Headers.ETag.IsWeak)
                    result.ETag = resp.Headers.ETag.Tag;
                if (resp.Content.Headers.LastModified.HasValue)
                    result.LastModified = resp.Content.Headers.LastModified.Value
                        .ToUniversalTime().ToString("R");

                // 响应体流读完/释放时把响应消息与池租约一并释放，
                // 否则连接不会归还连接池（每次泄漏一条连接，跑一会儿就卡死）。
                result.Stream = new OwnedStream(body, resp, lease);
                resp = null;
                lease = null;

                // 只读诊断：记一条活跃连接，ChunkResponse.Dispose 里配对减掉。
                ConnectionCounter.OnOpened();
                result.Counted = true;
                return result;
            }
            catch
            {
                if (resp != null)
                {
                    try { resp.Dispose(); }
                    catch { /* 失败收尾：响应释放失败不能盖住原始异常。 */ }
                }
                if (lease != null) lease.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 发请求并等到响应头。超时 CTS 只管这一段（连接 + 响应头），
        /// 响应体读取的超时由上层 Chunk.Timeout 看门狗管 —— 两段混在一起
        /// 会把「慢但在下」的大分片误杀。
        /// </summary>
        /// <remarks>
        /// 超时（非用户取消）统一转成带内层 <see cref="TimeoutException"/> 的
        /// <see cref="HttpRequestException"/>：调度层的动量错误判据
        /// （IsMomentumError / RetryPolicy.IsTransportIo）认它，会走退避重试；
        /// 裸 TimeoutException 不在白名单里会被当致命错误判死整个任务。
        /// 用户取消原样抛 OperationCanceledException，调度层据取消令牌静默收尾。
        /// </remarks>
        internal static async Task<HttpResponseMessage> SendForHeadersAsync(
            HttpClient client, HttpRequestMessage msg, int timeoutMs,
            CancellationToken cancel)
        {
            if (timeoutMs <= 0)
            {
                return await client.SendAsync(msg,
                    HttpCompletionOption.ResponseHeadersRead, cancel)
                    .ConfigureAwait(false);
            }

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel))
            {
                cts.CancelAfter(timeoutMs);
                try
                {
                    return await client.SendAsync(msg,
                        HttpCompletionOption.ResponseHeadersRead, cts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException ex)
                    when (!cancel.IsCancellationRequested && cts.IsCancellationRequested)
                {
                    throw new HttpRequestException(
                        "等待响应头超时（" + timeoutMs + " 毫秒）",
                        new TimeoutException("响应头超时", ex));
                }
            }
        }

        private static void ParseContentRangeFallback(HttpResponseMessage resp, ChunkResponse result)
        {
            System.Collections.Generic.IEnumerable<string> values;
            if (!resp.Content.Headers.TryGetValues("Content-Range", out values))
                return;
            foreach (string range in values)
            {
                if (string.IsNullOrEmpty(range)) continue;
                // bytes 0-1023/186678707
                int slash = range.IndexOf('/');
                int dash = range.IndexOf('-');
                if (dash > 0)
                {
                    string startTxt = range.Substring(0, dash).Trim();
                    int sp = startTxt.IndexOf(' ');
                    if (sp >= 0) startTxt = startTxt.Substring(sp + 1).Trim();
                    long v;
                    if (long.TryParse(startTxt, out v)) result.ContentRangeStart = v;
                }
                if (slash > 0 && slash + 1 < range.Length)
                {
                    long v;
                    if (long.TryParse(range.Substring(slash + 1).Trim(), out v))
                        result.ContentRangeTotal = v;
                }
                return;
            }
        }

        /// <summary>
        /// 把「响应体流 + HttpResponseMessage + 池租约」绑在一起：
        /// 流被 Dispose 时连带释放响应消息（连接归还 handler 池）
        /// 与租约（退役池计数归零时释放 client）。
        /// </summary>
        private sealed class OwnedStream : Stream
        {
            private readonly Stream _inner;
            private readonly IDisposable _owner;
            private readonly IDisposable _lease;
            private int _disposed;

            public OwnedStream(Stream inner, IDisposable owner, IDisposable lease)
            {
                _inner = inner;
                _owner = owner;
                _lease = lease;
            }

            public override bool CanRead { get { return _inner.CanRead; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position
            {
                get { throw new NotSupportedException(); }
                set { throw new NotSupportedException(); }
            }

            public override int Read(byte[] buffer, int offset, int count)
                => _inner.Read(buffer, offset, count);

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
                CancellationToken cancellationToken)
                => _inner.ReadAsync(buffer, offset, count, cancellationToken);

            public override ValueTask<int> ReadAsync(Memory<byte> buffer,
                CancellationToken cancellationToken = default)
                => _inner.ReadAsync(buffer, cancellationToken);

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

            protected override void Dispose(bool disposing)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                try { if (disposing) _inner.Dispose(); } catch { /* 包在响应外的只读流：内层流释放失败不影响外层释放与连接计数。 */ }
                try { _owner.Dispose(); } catch { /* HttpResponseMessage 释放失败无补救，它此后不再被使用。 */ }
                try { _lease.Dispose(); } catch { /* 租约释放失败只影响退役池回收时机，不影响下载。 */ }
                base.Dispose(disposing);
            }
        }
    }
}
