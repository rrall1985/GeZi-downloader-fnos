// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Generic;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 任务速度的**滑动窗口平滑**与 ETA 估算（纯计算，时间由调用方注入，
    /// 可自检）。0.0.11 新增，供 Web 层任务 DTO 用。
    ///
    /// <para>
    /// 为什么不用引擎的 DisplaySpeed 直接展示：它在任务刚启动时为 0、
    /// 暂停/续传后窗口里还留着旧采样，且没有 ETA。DTO 速度必须与
    /// 「已下载字节」同源才可信 —— 这里直接对累计已下载字节做
    /// 最近 <see cref="WindowMs"/> 毫秒的差分：速度 = 窗口内字节增量 ÷
    /// 窗口时长。停滞时查询时刻本身就是窗口右端，速度随停滞时长自然
    /// 衰减到 0，不会挂着一个假的高速；续传时字节回退（安全余量）
    /// 触发窗口重置，不会算出负速度。
    /// </para>
    /// </summary>
    public sealed class SpeedWindow
    {
        /// <summary>滑动窗口长度（毫秒）。5 秒与引擎 DisplaySpeed 同口径。</summary>
        public const long WindowMs = 5000;

        /// <summary>窗口跨度不足此时长时速度不可信，沿用上次值（启动瞬间防跳变）。</summary>
        public const long MinSpanMs = 500;

        private readonly List<(long AtMs, long Bytes)> _samples = new();
        private double _lastBps;

        /// <summary>喂一个采样点（累计已下载字节 + 当前毫秒时刻）。</summary>
        public void Sample(long downloadedBytes, long nowMs)
        {
            if (downloadedBytes < 0) downloadedBytes = 0;
            if (_samples.Count > 0)
            {
                var last = _samples[_samples.Count - 1];
                // 续传回退/任务重置：累计字节倒退，旧窗口全部作废重记
                if (downloadedBytes < last.Bytes)
                {
                    _samples.Clear();
                    _lastBps = 0;
                }
                else if (nowMs <= last.AtMs)
                {
                    // 同一时刻的重复采样只更新字节，不新增点
                    _samples[_samples.Count - 1] = (last.AtMs, downloadedBytes);
                    Prune(nowMs);
                    return;
                }
            }
            _samples.Add((nowMs, downloadedBytes));
            Prune(nowMs);
        }

        /// <summary>清空窗口（暂停/续传/任务结束时调用，速度归零）。</summary>
        public void Reset()
        {
            _samples.Clear();
            _lastBps = 0;
        }

        /// <summary>
        /// 当前平滑速度（字节/秒）。以 nowMs 为窗口右端：
        /// 最后采样之后没有新字节时，分子不变、分母变长，速度自动衰减。
        /// </summary>
        public double BpsAt(long nowMs)
        {
            if (_samples.Count == 0)
                return 0;
            Prune(nowMs);
            var first = _samples[0];
            var last = _samples[_samples.Count - 1];
            long span = nowMs - first.AtMs;
            if (span < MinSpanMs)
                return _lastBps;
            long delta = last.Bytes - first.Bytes;
            if (delta < 0) delta = 0;
            double bps = delta * 1000.0 / span;
            _lastBps = bps;
            return bps;
        }

        /// <summary>
        /// 预计剩余秒数。已下完返回 0；速度太低/未知返回 -1
        /// （前端显示「--」，绝不编一个天文数字）。
        /// </summary>
        public long EtaSeconds(long downloadedBytes, long totalBytes, long nowMs)
        {
            if (totalBytes > 0 && downloadedBytes >= totalBytes)
                return 0;
            if (totalBytes <= 0)
                return -1;
            double bps = BpsAt(nowMs);
            if (bps < 1024)
                return -1;
            double eta = (totalBytes - downloadedBytes) / bps;
            if (eta > 7L * 24 * 3600)
                return -1; // 超过一周的估计没有展示意义
            return (long)Math.Ceiling(eta);
        }

        private void Prune(long nowMs)
        {
            // 保留窗口内采样 + 窗口左界外最近的一个（差分左端点）
            long cutoff = nowMs - WindowMs;
            int drop = 0;
            while (drop + 1 < _samples.Count && _samples[drop + 1].AtMs <= cutoff)
                drop++;
            if (drop > 0)
                _samples.RemoveRange(0, drop);
        }
    }
}
