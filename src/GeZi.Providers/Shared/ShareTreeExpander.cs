// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;

namespace GeZi.Providers.Shared
{
    /// <summary>递归展开分享目录的上限与并发设置。</summary>
    public sealed class ShareTreeOptions
    {
        /// <summary>最大目录深度（根目录为 0）。超过深度的子目录不再展开并标记截断。</summary>
        public int MaxDepth { get; set; } = 10;

        /// <summary>最多收集的条目数（文件+目录）。达到后停止并标记截断。</summary>
        public int MaxEntries { get; set; } = 5000;

        /// <summary>最多展开的目录数。达到后停止并标记截断。</summary>
        public int MaxDirs { get; set; } = 1000;

        /// <summary>同时列目录的并发上限（每家 ListShare 都会换 token，别打太猛）。</summary>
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
    /// 把分享目录递归展开成带相对路径的扁平列表（先序，保留层级信息）。
    /// provider 无关：只依赖 <see cref="IPanProvider.ListShareAsync"/>，
    /// 因此可用 mock provider 离线验证。
    /// 防爆措施：深度/条目/目录三重上限、已访问目录 fid 去重防环、
    /// 文件 fid 去重、列目录并发限流、单目录失败只记录不拖垮整体
    /// （根目录失败除外——那意味着分享本身不可用，直接抛给调用方）。
    /// </summary>
    public static class ShareTreeExpander
    {
        public static async Task<ShareTreeResult> ExpandAsync(
            IPanProvider provider, PanShareRef shareRef, string rootFid,
            ShareTreeOptions options = null, CancellationToken cancel = default)
        {
            if (provider == null) throw new ArgumentNullException("provider");
            if (shareRef == null) throw new ArgumentNullException("shareRef");
            options = options ?? new ShareTreeOptions();

            var state = new State(options);
            var root = await ListDirAsync(provider, shareRef, rootFid ?? "0", state, cancel)
                .ConfigureAwait(false);
            state.DirsExpanded = 1;

            var result = new ShareTreeResult();
            await WalkAsync(provider, shareRef, root, "", 0, state, result, cancel)
                .ConfigureAwait(false);

            result.Truncated = state.Truncated;
            result.TruncateReason = state.TruncateReason;
            result.DirsExpanded = state.DirsExpanded;
            result.DuplicatesSkipped = state.DuplicatesSkipped;
            result.Errors.AddRange(state.Errors);
            return result;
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
            IPanProvider provider, PanShareRef shareRef, string fid,
            State state, CancellationToken cancel)
        {
            await state.Gate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                return await provider.ListShareAsync(shareRef, fid, cancel)
                    .ConfigureAwait(false) ?? new List<PanFileEntry>();
            }
            finally
            {
                state.Gate.Release();
            }
        }

        private static async Task WalkAsync(
            IPanProvider provider, PanShareRef shareRef,
            IReadOnlyList<PanFileEntry> entries, string parentPath, int depth,
            State state, ShareTreeResult result, CancellationToken cancel)
        {
            // 先按顺序登记本层条目并收集待展开子目录，保证先序输出稳定；
            // 子目录的列举并发进行，展开顺序仍按登记顺序拼接。
            var slots = new List<object>(); // ShareTreeEntry 或 Task<List<ShareTreeEntry>>
            var dirTasks = new List<Task<List<ShareTreeEntry>>>();

            foreach (var entry in entries)
            {
                cancel.ThrowIfCancellationRequested();
                if (entry == null || string.IsNullOrEmpty(entry.Name))
                    continue;
                string rel = string.IsNullOrEmpty(parentPath)
                    ? entry.Name
                    : parentPath + "/" + entry.Name;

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
                    var dirEntry = new ShareTreeEntry
                    {
                        Entry = CloneWithPath(entry, rel),
                        RelativePath = rel,
                        Depth = depth,
                    };
                    slots.Add(dirEntry);

                    if (depth >= state.Options.MaxDepth)
                    {
                        state.MarkTruncated("目录深度达到上限 " + state.Options.MaxDepth + "，更深层级未展开");
                        continue;
                    }
                    if (Interlocked.Increment(ref state.DirsExpanded) > state.Options.MaxDirs)
                    {
                        state.MarkTruncated("展开目录数达到上限 " + state.Options.MaxDirs + "，已截断");
                        continue;
                    }
                    var task = ExpandDirAsync(provider, shareRef, entry, rel, depth + 1, state, cancel);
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
                        Depth = depth,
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
            IPanProvider provider, PanShareRef shareRef, PanFileEntry dir,
            string rel, int depth, State state, CancellationToken cancel)
        {
            var sub = new ShareTreeResult();
            IReadOnlyList<PanFileEntry> children;
            try
            {
                children = await ListDirAsync(provider, shareRef, dir.Fid ?? "0", state, cancel)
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
            await WalkAsync(provider, shareRef, children, rel, depth, state, sub, cancel)
                .ConfigureAwait(false);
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
