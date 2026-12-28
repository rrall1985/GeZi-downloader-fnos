// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 给「必须同步阻塞的原生调用」用的专用线程池（上游 v2.5.0，2026-12-20）。
    /// </summary>
    /// <remarks>
    /// OpenSSL 的 <c>SSL_read</c> / 握手是阻塞的。原来这些调用直接扔进 .NET 线程池，
    /// UC 开几百条连接就会把全局池占满 —— 线程池补线程的速度跟不上时，
    /// Web 宿主的 await 回调排在后面，界面与其它网盘一起卡。
    /// 这里用固定 256 个后台线程隔离，全局线程池永远不受影响；
    /// 256 等于 UC 的常用最高档位，不会成为瓶颈。
    /// 静态构造只在首次访问时跑（即第一次走 UC OpenSSL 通道），不用 UC 不付代价。
    /// </remarks>
    public static class BlockingIoPool
    {
        /// <summary>工作线程数。</summary>
        public const int ThreadCount = 256;

        /// <summary>线程栈大小：这些线程只做网络读写，512 KiB 绰绰有余，还能省虚拟内存。</summary>
        private const int StackBytes = 512 * 1024;

        private static readonly BlockingCollection<Action> Queue = new BlockingCollection<Action>();

        static BlockingIoPool()
        {
            for (int i = 0; i < ThreadCount; i++)
            {
                var t = new Thread(Loop, StackBytes)
                {
                    IsBackground = true,
                    Name = "gezi-blocking-io-" + i,
                };
                t.Start();
            }
        }

        /// <summary>把一段阻塞工作交给专用线程执行。</summary>
        public static Task<T> RunAsync<T>(Func<T> work, CancellationToken cancel)
        {
            if (work == null) throw new ArgumentNullException("work");

            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (cancel.IsCancellationRequested)
            {
                tcs.TrySetCanceled();
                return tcs.Task;
            }

            Queue.Add(() =>
            {
                if (cancel.IsCancellationRequested)
                {
                    tcs.TrySetCanceled();
                    return;
                }

                try
                {
                    tcs.TrySetResult(work());
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            return tcs.Task;
        }

        private static void Loop()
        {
            foreach (Action work in Queue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch
                {
                    // work 自己把异常写进 TaskCompletionSource；这里兜住「投递动作本身」抛出的意外。
                }
            }
        }
    }
}
