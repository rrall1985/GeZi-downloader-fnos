// GeZi Web — 我的网盘 / 直链取链 / 批量导入（DownloadManager partial）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.Shared;

namespace GeZi.Web;

/// <summary>
/// 自有目录列表的纯逻辑：关键词过滤 + 目录在前按名称排序 + 上限截断。
/// provider 没有搜索 API，keyword 是对当前目录（已由 provider 翻完所有页）
/// 的服务端过滤，只匹配当前层级名称，不递归子目录。
/// </summary>
public static class OwnDriveList
{
    public const int MaxReturn = 2000;

    public static (int total, bool truncated, List<PanFileEntry> page) FilterSortCap(
        IList<PanFileEntry> entries, string keyword, int cap = MaxReturn)
    {
        string kw = (keyword ?? "").Trim();
        var filtered = new List<PanFileEntry>();
        if (entries != null)
        {
            foreach (var e in entries)
            {
                if (e == null || string.IsNullOrEmpty(e.Name)) continue;
                if (kw.Length > 0
                    && e.Name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                filtered.Add(e);
            }
        }
        filtered.Sort((a, b) =>
        {
            if (a.IsDir != b.IsDir) return a.IsDir ? -1 : 1; // 目录在前
            int byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0
                ? byName
                : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
        });
        int total = filtered.Count;
        if (cap < 0) cap = 0;
        bool truncated = total > cap;
        var page = truncated ? filtered.GetRange(0, cap) : filtered;
        return (total, truncated, page);
    }
}

public sealed partial class DownloadManager
{
    /// <summary>按 id 取账号，不存在抛中文错误（新 API 统一入口）。</summary>
    internal AccountRecord RequireAccount(string accountId)
    {
        var account = _state?.FindAccount(accountId);
        if (account == null)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(accountId)
                ? "请先选择已登录账号"
                : "账号不存在，请先在「账号管理」中添加账号");
        return account;
    }

    private static void RequireLoggedIn(IPanProvider provider, AccountRecord account)
    {
        if (!provider.IsLoggedIn)
            throw new InvalidOperationException(
                $"账号「{account.Label}」尚未登录{PanUrlParser.DisplayNameOf(account.Kind)}或登录态不可用，请重新填写凭据");
    }

    // ── 我的网盘 ──────────────────────────────────────────────────────

    /// <summary>
    /// 列自有网盘某目录。provider 内部已翻完所有页；keyword 在服务端
    /// 过滤当前目录（无搜索 API）；返回上限 2000，total 为过滤后总数。
    /// </summary>
    public async Task<object> ListOwnDirAsync(string accountId, string parentId, string keyword)
    {
        var account = RequireAccount(accountId);
        string parent = string.IsNullOrWhiteSpace(parentId) ? "0" : parentId.Trim();
        var provider = CreateProvider(account.Kind, account, out var unsubscribe);
        try
        {
            RequireLoggedIn(provider, account);
            var own = await provider.ListOwnDirAsync(parent).ConfigureAwait(false);
            var mapped = new List<PanFileEntry>();
            if (own != null)
                foreach (var e in own)
                {
                    var m = ShareTreeExpander.ToPanEntry(e);
                    if (m == null) continue;
                    m.Token ??= "";
                    m.Md5 ??= "";
                    mapped.Add(m);
                }
            var (total, truncated, page) = OwnDriveList.FilterSortCap(mapped, keyword);
            WebLog.Instance.Info("drive",
                $"列自有目录 kind={account.Kind} account={account.Id} total={total} returned={page.Count} truncated={truncated}");
            return new
            {
                accountId = account.Id,
                kind = account.Kind.ToString(),
                kindName = PanUrlParser.DisplayNameOf(account.Kind),
                parentId = parent,
                total,
                truncated,
                entries = page.Select(e => EntryDto(e, e.Name, 0)).ToList(),
            };
        }
        catch (Exception ex)
        {
            WebLog.Instance.Warn("drive",
                $"列自有目录失败 kind={account.Kind} account={account.Id} error={ex.Message}");
            throw;
        }
        finally
        {
            PersistCredential(account.Id, provider);
            unsubscribe();
            provider.Dispose();
        }
    }

    /// <summary>
    /// 展开勾选的自有条目：文件夹递归（深度10/条目5000/目录1000/并发4/
    /// 去重/单目录失败上报，见 ShareTreeExpander.ExpandOwnAsync），
    /// 文件原样保留相对路径。
    /// </summary>
    public async Task<object> ExpandOwnAsync(string accountId, List<PanFileEntry> selected)
    {
        var account = RequireAccount(accountId);
        if (selected == null || selected.Count == 0)
            throw new ArgumentException("没有勾选的文件或文件夹");
        var provider = CreateProvider(account.Kind, account, out var unsubscribe);
        try
        {
            RequireLoggedIn(provider, account);
            var tree = await ShareTreeExpander.ExpandOwnAsync(provider, selected)
                .ConfigureAwait(false);
            WebLog.Instance.Info("drive",
                $"展开自有目录 kind={account.Kind} account={account.Id} selected={selected.Count} entries={tree.Entries.Count} errors={tree.Errors.Count} truncated={tree.Truncated}");
            return new
            {
                entries = tree.Entries
                    .Select(t => EntryDto(t.Entry, t.RelativePath, t.Depth)).ToList(),
                truncated = tree.Truncated,
                truncateReason = tree.TruncateReason,
                errors = tree.Errors.Select(e => (object)new
                {
                    relativePath = e.RelativePath,
                    error = e.Error,
                }).ToList(),
            };
        }
        catch (Exception ex)
        {
            WebLog.Instance.Warn("drive",
                $"展开自有目录失败 kind={account.Kind} account={account.Id} error={ex.Message}");
            throw;
        }
        finally
        {
            PersistCredential(account.Id, provider);
            unsubscribe();
            provider.Dispose();
        }
    }

    // ── 直链 ──────────────────────────────────────────────────────────

    /// <summary>直链有效期/外部工具使用提示（按网盘）。</summary>
    internal static string ExpiresHintFor(PanKind kind, bool anyStored)
    {
        string hint;
        switch (kind)
        {
            case PanKind.Quark:
                hint = "直链有效期有限（通常数小时内），过期后需重新取链；夸克直链在外部工具中通常需要携带登录 Cookie 才能下载，本导出不含 Cookie，可能无法直接使用。";
                break;
            case PanKind.Uc:
                hint = "直链有效期有限（通常数小时内），过期后需重新取链；UC 直链在外部工具中通常需要携带登录 Cookie 才能下载，本导出不含 Cookie，可能无法直接使用。";
                break;
            case PanKind.Aliyun:
                hint = "直链有效期有限（通常数小时内），过期后需重新取链；阿里云盘直链一般可直接在外部工具中使用。";
                break;
            case PanKind.Xunlei:
                hint = "直链有效期有限（通常数小时内），过期后需重新取链；迅雷直链一般可直接在外部工具中使用，但可能受账号与风控限制。";
                break;
            case PanKind.C139:
                hint = "移动云盘直链为预签名地址（约 900 秒有效），过期后需重新取链；外部工具需带 PC 浏览器 UA 与 yun.139.com Referer。";
                break;
            case PanKind.Pan115:
                hint = "115 直链有效期有限（约 900 秒），且下载必须携带取链下发的 Cookie 与 115Browser UA，本导出不含 Cookie，外部工具通常无法直接使用。";
                break;
            case PanKind.Tianyi:
                hint = "天翼直链有效期有限，过期后需重新取链；一般可直接在外部工具中使用（不要携带登录 Cookie）。";
                break;
            case PanKind.PikPak:
                hint = "PikPak 直链为预签名地址，有效期有限，过期后需重新取链；外部工具请只带安卓 UA，不要携带 Cookie/Authorization。";
                break;
            default:
                hint = "直链有效期有限，过期后需重新取链。";
                break;
        }
        if (anyStored)
            hint += "取链时已转存到你的网盘临时目录，外部下载完成前请勿删除该转存文件，否则直链会失效。";
        return hint;
    }

    /// <summary>
    /// 批量取直链（分享或自有）。先整批调用，整批失败则逐条重试隔离失败
    /// （并发限流 4）；整批成功但缺失的条目给 error。
    /// 直链不落盘、不进日志（日志只记数量）。
    /// </summary>
    public async Task<object> GetLinksAsync(
        string accountId, string source, PanShareRef shareRef, List<PanFileEntry> files)
    {
        var account = RequireAccount(accountId);
        if (files == null || files.Count == 0)
            throw new ArgumentException("没有选中的文件");
        bool isOwn = string.Equals(source, "own", StringComparison.OrdinalIgnoreCase);
        if (!isOwn && !string.Equals(source, "share", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("来源只能是 share（分享）或 own（我的网盘）");
        if (!isOwn && (shareRef == null || string.IsNullOrEmpty(shareRef.ShareId)))
            throw new ArgumentException("缺少分享信息，请先解析分享链接");
        if (!isOwn && account.Kind != shareRef.Kind)
            throw new InvalidOperationException(
                $"所选账号是{PanUrlParser.DisplayNameOf(account.Kind)}，与分享的{PanUrlParser.DisplayNameOf(shareRef.Kind)}不一致，请切换账号");

        PanKind kind = isOwn ? account.Kind : shareRef.Kind;
        var provider = CreateProvider(kind, account, out var unsubscribe);
        try
        {
            RequireLoggedIn(provider, account);
            Func<List<PanFileEntry>, Task<IReadOnlyList<DownloadLink>>> fetch = isOwn
                ? (Func<List<PanFileEntry>, Task<IReadOnlyList<DownloadLink>>>)
                    (fs => provider.GetOwnDownloadLinksAsync(fs))
                : (fs => provider.GetShareDownloadLinksAsync(shareRef, fs));

            var results = await FetchLinksWithFallbackAsync(files, fetch)
                .ConfigureAwait(false);
            int okCount = results.Count(r => string.IsNullOrEmpty(r.Error));
            bool anyStored = results.Any(r => !string.IsNullOrEmpty(r.StoredId));
            WebLog.Instance.Info("links",
                $"取直链 source={(isOwn ? "own" : "share")} kind={kind} account={account.Id} total={files.Count} ok={okCount} fail={files.Count - okCount}");
            return new
            {
                items = results.Select(r => (object)new
                {
                    fid = r.File.Fid ?? "",
                    name = r.File.Name ?? "",
                    size = r.Size,
                    relativePath = r.File.RelativePath ?? "",
                    url = r.Url ?? "",
                    error = r.Error ?? "",
                }).ToList(),
                okCount,
                failCount = files.Count - okCount,
                expiresHint = ExpiresHintFor(kind, anyStored),
            };
        }
        finally
        {
            PersistCredential(account.Id, provider);
            unsubscribe();
            provider.Dispose();
        }
    }

    internal sealed class LinkFetchResult
    {
        public PanFileEntry File;
        public string Url = "";
        public string Error = "";
        public long Size;
        public string StoredId = "";
    }

    /// <summary>
    /// 整批取链 + 失败逐条隔离（纯逻辑，fetch 可注入便于离线验证）。
    /// 结果与 files 同序；同 fid 多次出现按队列顺序消费返回链接。
    /// </summary>
    internal static async Task<List<LinkFetchResult>> FetchLinksWithFallbackAsync(
        List<PanFileEntry> files,
        Func<List<PanFileEntry>, Task<IReadOnlyList<DownloadLink>>> fetch)
    {
        var results = files.Select(f => new LinkFetchResult
        {
            File = f,
            Size = f.Size,
        }).ToList();

        IReadOnlyList<DownloadLink> batch = null;
        string batchError = null;
        try
        {
            batch = await fetch(files).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            batchError = ex.Message;
        }

        if (batch != null)
        {
            var byFid = new Dictionary<string, Queue<DownloadLink>>();
            var noFid = new Queue<DownloadLink>();
            foreach (var link in batch)
            {
                if (link == null) continue;
                if (string.IsNullOrEmpty(link.Fid)) { noFid.Enqueue(link); continue; }
                if (!byFid.TryGetValue(link.Fid, out var q))
                    byFid[link.Fid] = q = new Queue<DownloadLink>();
                q.Enqueue(link);
            }
            foreach (var r in results)
            {
                DownloadLink link = null;
                if (!string.IsNullOrEmpty(r.File.Fid)
                    && byFid.TryGetValue(r.File.Fid, out var q) && q.Count > 0)
                    link = q.Dequeue();
                else if (noFid.Count > 0)
                    link = noFid.Dequeue();
                ApplyLink(r, link);
            }
            return results;
        }

        // 整批失败：逐条重试隔离失败（并发限流 4），单条错误单独上报
        using var gate = new SemaphoreSlim(4);
        var tasks = results.Select(async r =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var links = await fetch(new List<PanFileEntry> { r.File })
                    .ConfigureAwait(false);
                var link = links?.FirstOrDefault(l =>
                    l != null && !string.IsNullOrEmpty(l.DownloadUrl));
                ApplyLink(r, link);
            }
            catch (Exception ex)
            {
                r.Error = WebLog.RedactExtra(ex.Message ?? "取直链失败");
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        // 逐条也拿不到且无具体错误时，用整批错误兜底说明
        foreach (var r in results)
            if (string.IsNullOrEmpty(r.Url) && string.IsNullOrEmpty(r.Error))
                r.Error = WebLog.RedactExtra(batchError ?? "取直链失败");
        return results;
    }

    private static void ApplyLink(LinkFetchResult r, DownloadLink link)
    {
        if (link != null && !string.IsNullOrEmpty(link.DownloadUrl))
        {
            r.Url = link.DownloadUrl;
            r.Error = "";
            if (r.Size <= 0 && link.Size > 0) r.Size = link.Size;
            r.StoredId = link.StoredId ?? "";
        }
        else
        {
            r.Url = "";
            r.Error = "未返回直链（文件可能已失效或无下载权限）";
        }
    }

    // ── 批量导入 ──────────────────────────────────────────────────────

    /// <summary>
    /// 批量解析混排文案：拆分 → 逐个递归解析（并发限流 3）。
    /// 账号选择：accountId 指定且网盘匹配用它，否则自动选该网盘第一个账号；
    /// 无对应账号该条 ok=false。单条失败不拖垮整体。
    /// </summary>
    public async Task<object> ParseShareBatchAsync(string text, string accountId)
    {
        var refs = ShareTextSplitter.Split(text);
        if (refs.Count == 0)
            throw new ArgumentException(
                "无法识别分享链接，请检查是否包含夸克 / UC / 阿里云盘 / 迅雷云盘 / 移动云盘 / 115网盘 / 天翼云盘 / PikPak 分享地址");

        var accounts = _state?.ListAccountRecords() ?? new List<AccountRecord>();
        AccountRecord preferred = string.IsNullOrWhiteSpace(accountId)
            ? null
            : accounts.FirstOrDefault(a => a.Id == accountId);

        var results = new object[refs.Count];
        var fileCounts = new int[refs.Count];
        var oks = new bool[refs.Count];
        using var gate = new SemaphoreSlim(3);
        var tasks = refs.Select(async (shareRef, index) =>
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var account = preferred != null && preferred.Kind == shareRef.Kind
                    ? preferred
                    : accounts.FirstOrDefault(a => a.Kind == shareRef.Kind);
                if (account == null)
                {
                    results[index] = BatchResultDto(index, shareRef, false,
                        $"尚未添加{PanUrlParser.DisplayNameOf(shareRef.Kind)}账号，请先在「账号管理」中添加",
                        "", null);
                    return;
                }
                try
                {
                    var outcome = await ParseShareRefAsync(shareRef, account, true)
                        .ConfigureAwait(false);
                    fileCounts[index] = outcome.FileCount;
                    oks[index] = true;
                    results[index] = BatchResultDto(index, shareRef, true, "",
                        account.Id, outcome);
                }
                catch (Exception ex)
                {
                    results[index] = BatchResultDto(index, shareRef, false,
                        WebLog.RedactExtra(ex.Message ?? "解析失败"),
                        account.Id, null);
                }
            }
            finally
            {
                gate.Release();
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);

        int okCount = oks.Count(o => o);
        WebLog.Instance.Info("share",
            $"批量解析 total={refs.Count} ok={okCount} fail={refs.Count - okCount} files={fileCounts.Sum()}");
        return new
        {
            results = results.ToList(),
            okCount,
            failCount = refs.Count - okCount,
            totalFiles = fileCounts.Sum(),
        };
    }

    private static object BatchResultDto(
        int index, PanShareRef shareRef, bool ok, string error,
        string accountId, ShareParseOutcome outcome) => new
    {
        index,
        kind = shareRef.Kind.ToString(),
        kindName = PanUrlParser.DisplayNameOf(shareRef.Kind),
        shareId = shareRef.ShareId,
        ok,
        error = error ?? "",
        accountId = accountId ?? "",
        share = ShareDto(shareRef),
        entries = outcome?.Entries ?? new List<object>(),
        truncated = outcome?.Truncated ?? false,
        truncateReason = outcome?.TruncateReason ?? "",
        errors = outcome?.Errors ?? new List<object>(),
    };

    /// <summary>
    /// 诊断包任务摘要：名称/状态/大小/进度/网盘/来源。
    /// 不含 shareId / token / 提取码 / 账号 id。
    /// </summary>
    internal List<object> ListJobSummaries()
    {
        return _jobs.Values.OrderByDescending(j => j.CreatedAt)
            .Select(j => (object)new
            {
                name = j.Name,
                status = j.Status,
                phase = j.Phase,
                size = j.Size,
                downloaded = j.Downloaded,
                percent = j.Percent,
                panKind = j.PanKind,
                sourceKind = j.SourceKind,
                error = WebLog.RedactExtra(j.Error ?? ""),
                createdAt = j.CreatedAt,
                finishedAt = j.FinishedAt,
            }).ToList();
    }
}
