// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;

namespace GeZi.Providers.Shared
{
    /// <summary>递归展开目录的上限与并发设置（分享与自有网盘共用）。</summary>
    public sealed class ShareTreeOptions
    {
        /// <summary>最大展开深度（分享根目录子项 / 自有勾选项为第 0 层）。超过深度的子目录不再展开并标记截断。</summary>
        public int MaxDepth { get; set; } = 10;

        /// <summary>最多收集的条目数（文件+目录）。达到后停止并标记截断。</summary>
        public int MaxEntries { get; set; } = 5000;

        /// <summary>最多展开的目录数。达到后停止并标记截断。</summary>
        public int MaxDirs { get; set; } = 1000;

        /// <summary>同时列目录的并发上限（每家列目录都可能换 token，别打太猛）。</summary>
        public int MaxConcurrency { get; set; } = 4;
    }

    /// <summary>展开后的一个条目：原条目 + 相对路径 + 深度。</summary>
    public sealed class ShareTreeEntry
    {
        public PanFileEntry Entry { get; set; }
        public string RelativePath { get; set; } = "";
        public int Depth { get; set; }
    }

    public sealed class ShareTreeError
    {
        public string RelativePath { get; set; } = "";
        public string Error { get; set; } = "";
    }

    public sealed class ShareTreeResult
    {
        /// <summary>先序（目录在前、其子项紧随）扁平列表，含目录项本身。</summary>
        public List<ShareTreeEntry> Entries { get; set; } = new List<ShareTreeEntry>();
        public List<ShareTreeError> Errors { get; set; } = new List<ShareTreeError>();
        public bool Truncated { get; set; }
        public string TruncateReason { get; set; } = "";
        public int DirsExpanded { get; set; }
        public int DuplicatesSkipped { get; set; }
    }

    /// <summary>
    /// 把目录递归展开成带相对路径的扁平列表（先序，保留层级信息）。
    /// 分享走 <see cref="ExpandAsync"/>（ListShareAsync），自有网盘走
    /// <see cref="ExpandOwnAsync"/>（ListOwnDirAsync）；两者共用同一套
    /// 防爆措施：深度/条目/目录三重上限、已访问目录 fid 去重防环、
    /// 文件 fid 去重、列目录并发限流、单目录失败只记录不拖垮整体
    /// （分享根目录失败除外——那意味着分享本身不可用，直接抛给调用方）。
    /// provider 无关，可用 mock provider 离线验证。
    /// </summary>
    public static class ShareTreeExpander
    {
        /// <summary>列一个目录的委托：入参目录 fid，返回其直接子项。</summary>
        private delegate Task<IReadOnlyList<PanFileEntry>> ListDirFunc(
            string fid, CancellationToken cancel);

        public static async Task<ShareTreeResult> ExpandAsync(
            IPanProvider provider, PanShareRef shareRef, string rootFid,
            ShareTreeOptions options = null, CancellationToken cancel = default)
        {
            if (provider == null) throw new ArgumentNullException("provider");
            if (shareRef == null) throw new ArgumentNullException("shareRef");
            options = options ?? new ShareTreeOptions();

            ListDirFunc list = (fid, ct) => provider.ListShareAsync(shareRef, fid, ct);
            var state = new State(options);
            // 根目录失败直接抛（分享不可用）；其余目录失败只记录。
            var root = await ListDirAsync(list, rootFid ?? "0", state, cancel)
                .ConfigureAwait(false);
            state.DirsExpanded = 1;

            var nodes = (root ?? new List<PanFileEntry>())
                .Select(e => new Node(e, e == null ? "" : e.Name, 0, 0)).ToList();
            var result = new ShareTreeResult();
            await WalkAsync(list, nodes, state, result, cancel).ConfigureAwait(false);
            return Finish(state, result);
        }

        /// <summary>
        /// 展开自有网盘里勾选的条目：文件原样保留相对路径；文件夹递归展开，
        /// 子项相对路径 = 文件夹相对路径 + "/" + 子项名，深度随之递增
        /// （勾选项本身的深度由其相对路径段数推导）。
        /// 勾选目录列举失败只记进 Errors，不抛（与分享根目录不同：
        /// 这里每个勾选项都是独立入口，一个坏了不该拖垮其余勾选项）。
        /// </summary>
        public static async Task<ShareTreeResult> ExpandOwnAsync(
            IPanProvider provider, IList<PanFileEntry> selected,
            ShareTreeOptions options = null, CancellationToken cancel = default)
        {
            if (provider == null) throw new ArgumentNullException("provider");
            if (selected == null) throw new ArgumentNullException("selected");
            options = options ?? new ShareTreeOptions();

            ListDirFunc list = async (fid, ct) =>
            {
                var own = await provider.ListOwnDirAsync(
                    string.IsNullOrEmpty(fid) ? "0" : fid, ct).ConfigureAwait(false);
                var mapped = new List<PanFileEntry>();
                if (own != null)
                    foreach (var e in own)
                        if (e != null) mapped.Add(ToPanEntry(e));
                return mapped;
            };

            var nodes = new List<Node>();
            foreach (var e in selected)
            {
                if (e == null || string.IsNullOrEmpty(e.Name)) continue;
                string rel = string.IsNullOrWhiteSpace(e.RelativePath)
                    ? e.Name
                    : e.RelativePath.Trim().Trim('/');
                if (rel.Length == 0) rel = e.Name;
                int depth = rel.Split('/').Length - 1;
                nodes.Add(new Node(e, rel, depth, 0));
            }

            var state = new State(options);
            var result = new ShareTreeResult();
            await WalkAsync(list, nodes, state, result, cancel).ConfigureAwait(false);
            return Finish(state, result);
        }

        /// <summary>自有目录条目（QuarkFileEntry）→ 统一条目（PanFileEntry）。</summary>
        public static PanFileEntry ToPanEntry(QuarkFileEntry e)
        {
            if (e == null) return null;
            return new PanFileEntry
            {
                Fid = e.Fid,
                Name = e.Name,
                Size = e.Size,
                IsDir = e.IsDir,
                Token = e.Token,
            };
        }

        private static ShareTreeResult Finish(State state, ShareTreeResult result)
        {
            result.Truncated = state.Truncated;
            result.TruncateReason = state.TruncateReason;
            result.DirsExpanded = state.DirsExpanded;
            result.DuplicatesSkipped = state.DuplicatesSkipped;
            result.Errors.AddRange(state.Errors);
            return result;
        }

        /// <summary>待登记节点：条目 + 相对路径 + 展示深度 + 展开层级（限深用）。</summary>
        private sealed class Node
        {
            public readonly PanFileEntry Entry;
            public readonly string RelativePath;
            public readonly int Depth;
            public readonly int Level;

            public Node(PanFileEntry entry, string relativePath, int depth, int level)
            {
                Entry = entry;
                RelativePath = relativePath ?? "";
                Depth = depth;
                Level = level;
            }
        }

        private sealed class State
        {
            public readonly ShareTreeOptions Options;
            public readonly SemaphoreSlim Gate;
            public readonly ConcurrentDictionary<string, byte> SeenDirs =
                new ConcurrentDictionary<string, byte>();
            public readonly ConcurrentDictionary<string, byte> SeenFiles =
                new ConcurrentDictionary<string, byte>();
            public readonly ConcurrentBag<ShareTreeError> Errors =
                new ConcurrentBag<ShareTreeError>();
            public int EntryCount;
            public int DirsExpanded;
            public int DuplicatesSkipped;
            public volatile bool Truncated;
            public string TruncateReason = "";

            public State(ShareTreeOptions options)
            {
                Options = options;
                Gate = new SemaphoreSlim(Math.Max(1, options.MaxConcurrency));
            }

            public void MarkTruncated(string reason)
            {
                if (Truncated) return;
                Truncated = true;
                TruncateReason = reason;
            }

            /// <summary>预留一个条目名额；超限返回 false 并标记截断。</summary>
            public bool TryReserveEntry()
            {
                if (Interlocked.Increment(ref EntryCount) <= Options.MaxEntries)
                    return true;
                MarkTruncated("条目数达到上限 " + Options.MaxEntries + "，已截断");
                return false;
            }
        }

        private static async Task<IReadOnlyList<PanFileEntry>> ListDirAsync(
            ListDirFunc list, string fid, State state, CancellationToken cancel)
        {
            await state.Gate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                return await list(fid, cancel).ConfigureAwait(false)
                    ?? new List<PanFileEntry>();
            }
            finally
            {
                state.Gate.Release();
            }
        }

        private static async Task WalkAsync(
            ListDirFunc list, List<Node> nodes,
            State state, ShareTreeResult result, CancellationToken cancel)
        {
            // 先按顺序登记本层条目并收集待展开子目录，保证先序输出稳定；
            // 子目录的列举并发进行，展开顺序仍按登记顺序拼接。
            var slots = new List<object>(); // ShareTreeEntry 或 Task<List<ShareTreeEntry>>
            var dirTasks = new List<Task<List<ShareTreeEntry>>>();

            foreach (var node in nodes)
            {
                cancel.ThrowIfCancellationRequested();
                var entry = node.Entry;
                if (entry == null || string.IsNullOrEmpty(entry.Name))
                    continue;
                string rel = node.RelativePath;

                if (entry.IsDir)
                {
                    string fid = entry.Fid ?? "";
                    if (fid.Length > 0 && !state.SeenDirs.TryAdd(fid, 0))
                    {
                        Interlocked.Increment(ref state.DuplicatesSkipped);
                        continue;
                    }
                    if (!state.TryReserveEntry())
                        continue;
                    slots.Add(new ShareTreeEntry
                    {
                        Entry = CloneWithPath(entry, rel),
                        RelativePath = rel,
                        Depth = node.Depth,
                    });

                    if (node.Level >= state.Options.MaxDepth)
                    {
                        state.MarkTruncated("目录深度达到上限 " + state.Options.MaxDepth + "，更深层级未展开");
                        continue;
                    }
                    if (Interlocked.Increment(ref state.DirsExpanded) > state.Options.MaxDirs)
                    {
                        state.MarkTruncated("展开目录数达到上限 " + state.Options.MaxDirs + "，已截断");
                        continue;
                    }
                    var task = ExpandDirAsync(list, entry, rel, node.Depth, node.Level, state, cancel);
                    dirTasks.Add(task);
                    slots.Add(task);
                }
                else
                {
                    string fid = entry.Fid ?? "";
                    if (fid.Length > 0 && !state.SeenFiles.TryAdd(fid, 0))
                    {
                        Interlocked.Increment(ref state.DuplicatesSkipped);
                        continue;
                    }
                    if (!state.TryReserveEntry())
                        continue;
                    slots.Add(new ShareTreeEntry
                    {
                        Entry = CloneWithPath(entry, rel),
                        RelativePath = rel,
                        Depth = node.Depth,
                    });
                }
            }

            if (dirTasks.Count > 0)
                await Task.WhenAll(dirTasks).ConfigureAwait(false);

            foreach (var slot in slots)
            {
                if (slot is ShareTreeEntry single)
                    result.Entries.Add(single);
                else if (slot is Task<List<ShareTreeEntry>> task)
                    result.Entries.AddRange(task.Result);
            }
        }

        private static async Task<List<ShareTreeEntry>> ExpandDirAsync(
            ListDirFunc list, PanFileEntry dir, string rel, int depth, int level,
            State state, CancellationToken cancel)
        {
            var sub = new ShareTreeResult();
            IReadOnlyList<PanFileEntry> children;
            try
            {
                children = await ListDirAsync(list, dir.Fid ?? "0", state, cancel)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 单目录失败不拖垮整体：记录路径与原因，其余目录继续。
                state.Errors.Add(new ShareTreeError
                {
                    RelativePath = rel,
                    Error = ex.Message ?? ex.GetType().Name,
                });
                return sub.Entries;
            }
            var nodes = (children ?? new List<PanFileEntry>())
                .Select(e => new Node(e,
                    e == null ? rel : rel + "/" + e.Name, depth + 1, level + 1))
                .ToList();
            await WalkAsync(list, nodes, state, sub, cancel).ConfigureAwait(false);
            return sub.Entries;
        }

        private static PanFileEntry CloneWithPath(PanFileEntry entry, string rel)
        {
            var clone = entry.Clone();
            clone.RelativePath = rel;
            return clone;
        }
    }
}
