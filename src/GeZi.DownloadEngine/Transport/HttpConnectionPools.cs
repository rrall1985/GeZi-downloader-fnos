// GeZi 鸽子下载器
// Copyright (C) 2026 GeZi contributors
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// HTTP/1.1 取流连接池（0.0.6 新增，替代旧版兼容层取流的 ServicePoint 池）。
//
// 为什么自己管池而不是一个全局 HttpClient：
//   1. 多直链分池：三条链同域名时必须各走各的 TCP 身份（见
//      ChunkRequest.PoolKey），全局单例会让它们挤进同一个池，
//      服务端按连接限速时额度不叠加。
//   2. 连接上限跟随真实并发：MaxConnectionsPerServer 必须随任务并发
//      涨上去（历史上硬编码 64 把 256 线程任务卡死在 64 条 TCP）。
//      handler 的这个属性建好后不能改，所以超限时重建该池 client，
//      旧 client 等在飞请求全部结束再释放，绝不中断正在下的分片。
//   3. 代理变更生效：handler 的代理在构造时定死。池键带上
//      NetworkOptions.ProxyGeneration，设置页改完代理后新请求自动落到
//      按新代理建的池；旧代次池退役、闲置后释放，不泄漏 socket。
//
// 租约（Lease）语义：Acquire 拿到 client 的同时记一笔在飞计数，
// Dispose 时归还。响应体流把租约绑在自己身上（OwnedStream），
// 流释放 = 连接归还 handler 池 + 租约归还，两件事一起发生。

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using GeZi.Core.Support;

namespace GeZi.DownloadEngine.Transport
{
    /// <summary>
    /// 按「池键 + 代理代次」缓存 <see cref="HttpClient"/> 的连接池登记表。
    /// 线程安全；池管理锁只在取/还租约时短暂持有，不跨网络等待。
    /// </summary>
    internal static class HttpConnectionPools
    {
        /// <summary>调用方没给并发数时的默认连接上限（与旧版取流一致）。</summary>
        private const int DefaultLimit = 64;

        /// <summary>连接上限的硬顶，防止异常并发数把 handler 撑爆。</summary>
        private const int MaxLimit = 8192;

        /// <summary>退役/闲置池的清扫间隔。</summary>
        private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(60);

        /// <summary>非退役池闲置多久后回收（host 不再用时不留 socket）。</summary>
        private static readonly TimeSpan IdleRetireAfter = TimeSpan.FromMinutes(10);

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Pool> Pools =
            new Dictionary<string, Pool>(StringComparer.Ordinal);
        private static DateTime _lastSweepUtc = DateTime.UtcNow;

        internal sealed class Pool
        {
            public HttpClient Client;
            public int Limit;
            public int Generation;
            public bool AllowAutoRedirect;
            public int InFlight;
            public bool Retired;
            public DateTime LastUsedUtc;
        }

        /// <summary>
        /// 一次取流的池租约。持有期间池不会被释放；
        /// <see cref="Dispose"/> 归还计数，退役池计数归零时真正释放 client。
        /// </summary>
        internal sealed class Lease : IDisposable
        {
            private Pool _pool;

            internal Lease(Pool pool)
            {
                _pool = pool;
            }

            public HttpClient Client
            {
                get { return _pool.Client; }
            }

            public void Dispose()
            {
                Pool pool = Interlocked.Exchange(ref _pool, null);
                if (pool == null) return;
                Release(pool);
            }
        }

        /// <summary>
        /// 取一个池的租约。
        /// </summary>
        /// <param name="poolKey">池键（多直链为 host#链序号，单链为 host）。</param>
        /// <param name="connectionLimit">
        /// 期望的并发连接上限；≤0 表示不指定（新池用默认 64，已有池保持现值）。
        /// 只增不减：已有池上限小于期望值时重建该池（旧池退役、在飞不中断），
        /// 大于等于期望值时原样复用，绝不把别的任务设好的更大预算降下来。
        /// </param>
        /// <param name="timeoutMs">
        /// 建池请求的超时（毫秒），用作 handler 的 ConnectTimeout；
        /// 池已存在时不改（handler 属性建后不可变），单请求总时限由调用方
        /// 的响应头 CTS 兜底，所以 ConnectTimeout 偏小也只是连接阶段更严。
        /// </param>
        /// <param name="allowAutoRedirect">是否跟随重定向（探测路径可关）。</param>
        public static Lease Acquire(string poolKey, int connectionLimit,
            int timeoutMs, bool allowAutoRedirect)
        {
            if (string.IsNullOrEmpty(poolKey)) poolKey = "";
            // 重定向开关是 handler 级属性：关重定向的探测与开重定向的取流
            // 不能共用一个池，否则两边轮流把对方的池重建掉。
            if (!allowAutoRedirect) poolKey += "|noredirect";
            int generation = NetworkOptions.ProxyGeneration;
            int want = connectionLimit > 0
                ? Math.Min(connectionLimit, MaxLimit)
                : 0;

            lock (Gate)
            {
                SweepLocked();

                Pool pool;
                Pools.TryGetValue(poolKey, out pool);

                bool rebuild = pool == null
                    || pool.Retired
                    || pool.Generation != generation
                    || pool.AllowAutoRedirect != allowAutoRedirect
                    || (want > 0 && want > pool.Limit);

                if (rebuild)
                {
                    // 新池：调用方给了明确并发数就按它建（给 2 就真的是 2，
                    // 不能被默认 64 抬高把上限架空）；没给才用默认 64。
                    // 已有池只增不减：不把别的任务设好的更大预算降下来。
                    int limit = pool != null && pool.Generation == generation
                        ? Math.Max(pool.Limit, want)
                        : (want > 0 ? want : DefaultLimit);
                    if (pool != null)
                        RetireLocked(pool);
                    pool = CreatePool(limit, generation, timeoutMs, allowAutoRedirect);
                    Pools[poolKey] = pool;
                }

                pool.InFlight++;
                pool.LastUsedUtc = DateTime.UtcNow;
                return new Lease(pool);
            }
        }

        private static Pool CreatePool(int limit, int generation,
            int timeoutMs, bool allowAutoRedirect)
        {
            int connectMs = timeoutMs > 0 ? timeoutMs : 30000;
            if (connectMs < 5000) connectMs = 5000;
            if (connectMs > 60000) connectMs = 60000;

            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = allowAutoRedirect,
                // 与旧版取流一致：50 次（handler 默认也是 50，写死防默认值漂移）。
                MaxAutomaticRedirections = 50,
                AutomaticDecompression = DecompressionMethods.None,
                // Cookie 由调用方按分片塞头，不用 CookieContainer，
                // 否则跨任务串 Cookie 且重定向时会自己改头。
                UseCookies = false,
                MaxConnectionsPerServer = limit,
                ConnectTimeout = TimeSpan.FromMilliseconds(connectMs),
                // 连接寿命上限：防 DNS 变更后还抱着旧 IP 不放（僵化连接
                // 是「域名已切新节点、下载还打旧节点」的经典来源）。
                // 到期只在当前请求结束后关闭，不中断在飞分片。
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                // 错误响应（403/503）我们不读响应体就释放：给 handler 一个
                // 有界的排空窗口尝试复用连接，超了就关连接，绝不无限等。
                ResponseDrainTimeout = TimeSpan.FromSeconds(2),
            };

            // 🚨 代理策略必须与 API 层一致：默认强制直连。
            // handler 不调这一步且 UseProxy 保持默认时，会回落到进程默认
            // 代理（系统代理），本机代理软件常把 CDN 请求劫持/限速并改变
            // TLS ClientHello 指纹触发夸克/UC 的 WAF。
            // 代理变更靠代次分池生效：本池的代理在构造这一刻定死，
            // 代次一变新请求就换新池，旧池退役释放。
            NetworkOptions.ApplyTo(handler);

            var client = new HttpClient(handler)
            {
                // 超时由每个请求的 CTS 控制（只管到响应头，流读取由
                // Chunk.Timeout 看门狗管），client 自身不设短超时，
                // 否则大分片读到一半会被 client 级超时掐断。
                Timeout = Timeout.InfiniteTimeSpan,
                // HTTP/1.1 与旧版取流语义一致；HTTP/2 仍走 H2ChunkTransport。
                DefaultRequestVersion = HttpVersion.Version11,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };

            return new Pool
            {
                Client = client,
                Limit = limit,
                Generation = generation,
                AllowAutoRedirect = allowAutoRedirect,
                InFlight = 0,
                Retired = false,
                LastUsedUtc = DateTime.UtcNow,
            };
        }

        private static void Release(Pool pool)
        {
            HttpClient toDispose = null;
            lock (Gate)
            {
                pool.InFlight--;
                pool.LastUsedUtc = DateTime.UtcNow;
                if (pool.Retired && pool.InFlight <= 0)
                    toDispose = pool.Client;
            }
            // 释放放在锁外：handler 释放会关 socket，不该堵住别的池取租约。
            if (toDispose != null)
            {
                try { toDispose.Dispose(); }
                catch { /* 退役池释放失败无补救，连接由 OS 回收。 */ }
            }
        }

        /// <summary>把池标退役；无在飞请求时立即释放，否则等租约归零。</summary>
        private static void RetireLocked(Pool pool)
        {
            pool.Retired = true;
            if (pool.InFlight <= 0)
            {
                // 调用方持有 Gate；这里直接释放是因为池已无在飞、
                // 且释放的是闲置连接。释放动作本身很快（关 socket）。
                try { pool.Client.Dispose(); }
                catch { /* 同 Release：退役释放失败不影响新池。 */ }
            }
        }

        /// <summary>
        /// 周期清扫：退役且无在飞的池（正常已在 Release 时释放，这里兜底）、
        /// 以及闲置过久的现役池，从登记表摘除并释放，防 host  churn 泄漏。
        /// 调用方必须持有 Gate。
        /// </summary>
        private static void SweepLocked()
        {
            DateTime now = DateTime.UtcNow;
            if (now - _lastSweepUtc < SweepInterval)
                return;
            _lastSweepUtc = now;

            List<string> dead = null;
            foreach (KeyValuePair<string, Pool> kv in Pools)
            {
                Pool pool = kv.Value;
                if (pool.InFlight > 0)
                    continue;
                if (pool.Retired || now - pool.LastUsedUtc > IdleRetireAfter)
                {
                    if (dead == null) dead = new List<string>();
                    dead.Add(kv.Key);
                }
            }
            if (dead == null) return;

            foreach (string key in dead)
            {
                Pool pool = Pools[key];
                Pools.Remove(key);
                pool.Retired = true;
                try { pool.Client.Dispose(); }
                catch { /* 清扫释放失败不影响取流，下一轮也不会再碰它。 */ }
            }
        }

        /// <summary>诊断用：当前登记的池数量（含退役未释放的）。</summary>
        internal static int PoolCount
        {
            get { lock (Gate) { return Pools.Count; } }
        }
    }
}
