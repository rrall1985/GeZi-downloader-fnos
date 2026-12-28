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
    /// 多任务连接配额的**公平分配**（纯计算，无 I/O、无状态，可自检）。
    ///
    /// <para>
    /// 🚨 为什么需要它（0.0.11）：Web 层此前每个任务独立按「单任务上限」
    /// 开连接 —— 3 个夸克任务各开 256 路 = 768 路，远超夸克 512 的账号配额，
    /// 服务端限流后总速度反而塌陷，且先启动的任务占满连接、后启动的被饿死。
    /// 本分配器在任务启动/结束/暂停/恢复/设置变更时重算每个在跑任务的
    /// 在飞连接配额（引擎侧 LiveParallelCap 动态生效，不打断已跑连接）。
    /// </para>
    /// <para>
    /// 算法：两级 max-min 公平（water-filling）。
    /// ① 先按网盘分组：每家网盘的预算在同网盘任务间均分，单任务不超过
    ///    自己的期望值（want，按文件大小/用户设置算出），小文件用不完的
    ///    份额自动让给同网盘大文件（不闲置、不饿死）；
    /// ② 再套全局预算：总和超全局时在全部任务间再做一次 max-min 均分
    ///    （上限为第①步的结果），保证整机连接总数有界。
    /// </para>
    /// <para>
    /// 保底：每个任务至少 1 路（配额 0 在引擎侧表示「不限」，绝不能下发 0；
    /// 且 0 路等于任务假死）。预算比任务数还小时宁可略超预算也要人人有
    /// 1 路能推进 —— 推进比严格守预算重要。
    /// </para>
    /// </summary>
    public static class FairConnAllocator
    {
        /// <summary>
        /// 计算每个任务的连接配额。
        /// </summary>
        /// <param name="wants">每任务期望连接数（&lt;1 按 1 算）。</param>
        /// <param name="panIndexes">每任务所属网盘下标（与 wants 等长）。</param>
        /// <param name="panBudgets">网盘下标 → 该网盘总预算（&lt;=0 表示该网盘不限）。</param>
        /// <param name="globalBudget">全局总预算（&lt;=0 表示不限）。</param>
        /// <returns>与 wants 等长的配额数组，每项 &gt;=1 且 &lt;= want。</returns>
        public static int[] Allocate(
            IReadOnlyList<int> wants,
            IReadOnlyList<int> panIndexes,
            IReadOnlyDictionary<int, int> panBudgets,
            int globalBudget)
        {
            int n = wants == null ? 0 : wants.Count;
            var caps = new int[n];
            for (int i = 0; i < n; i++)
                caps[i] = wants[i] < 1 ? 1 : wants[i];
            if (n == 0) return caps;

            // ① 按网盘分组均分
            var alloc = (int[])caps.Clone();
            if (panBudgets != null && panIndexes != null)
            {
                var groups = new Dictionary<int, List<int>>();
                for (int i = 0; i < n; i++)
                {
                    int pan = i < panIndexes.Count ? panIndexes[i] : 0;
                    if (!groups.TryGetValue(pan, out var list))
                        groups[pan] = list = new List<int>();
                    list.Add(i);
                }
                foreach (var kv in groups)
                {
                    if (!panBudgets.TryGetValue(kv.Key, out int budget) || budget <= 0)
                        continue; // 该网盘不限：保持 want
                    WaterFill(caps, kv.Value, budget, alloc);
                }
            }

            // ② 全局预算再均分一遍（上限 = 第①步结果）
            if (globalBudget > 0)
            {
                long sum = 0;
                for (int i = 0; i < n; i++) sum += alloc[i];
                if (sum > globalBudget)
                {
                    var all = new List<int>(n);
                    for (int i = 0; i < n; i++) all.Add(i);
                    var capped = (int[])alloc.Clone();
                    WaterFill(capped, all, globalBudget, alloc);
                }
            }

            for (int i = 0; i < n; i++)
                if (alloc[i] < 1) alloc[i] = 1;
            return alloc;
        }

        /// <summary>
        /// max-min 均分：把 budget 分给 indexes 里的任务，每任务不超过
        /// caps[i]，水位尽量齐平；用不完的份额（小文件 want 小）自动
        /// 抬高其余任务的水位。结果写回 alloc 的对应下标。
        /// budget &gt;= 任务数时人人至少 1 路；budget 更小时也人人 1 路
        /// （略超预算，见类注释保底原则）。
        /// </summary>
        private static void WaterFill(int[] caps, List<int> indexes, int budget, int[] alloc)
        {
            int m = indexes.Count;
            if (m == 0) return;
            if (budget < m) budget = m; // 保底 1 路/任务

            long wantSum = 0;
            foreach (int i in indexes) wantSum += caps[i];
            if (wantSum <= budget)
            {
                foreach (int i in indexes) alloc[i] = caps[i];
                return;
            }

            // 二分找水位 level：sum(min(cap, level)) <= budget 的最大 level
            int lo = 0, hi = budget;
            while (lo < hi)
            {
                int mid = lo + (hi - lo + 1) / 2;
                long s = 0;
                foreach (int i in indexes)
                    s += Math.Min(caps[i], mid);
                if (s <= budget) lo = mid;
                else hi = mid - 1;
            }
            int level = lo;
            long used = 0;
            foreach (int i in indexes)
            {
                alloc[i] = Math.Min(caps[i], level);
                used += alloc[i];
            }
            // 余数逐个发给还没到 cap 的任务（期望大的优先，同期望按顺序），
            // 保证总和恰好用满预算且差距不超过 1。
            long rest = budget - used;
            if (rest > 0)
            {
                var order = new List<int>(indexes);
                order.Sort((a, b) =>
                {
                    int byWant = caps[b].CompareTo(caps[a]);
                    return byWant != 0 ? byWant : a.CompareTo(b);
                });
                foreach (int i in order)
                {
                    if (rest <= 0) break;
                    if (alloc[i] < caps[i])
                    {
                        alloc[i]++;
                        rest--;
                    }
                }
            }
            foreach (int i in indexes)
                if (alloc[i] < 1) alloc[i] = 1;
        }
    }
}
