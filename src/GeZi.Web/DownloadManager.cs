// GeZi Web — 分享解析与下载任务调度
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Storage;
using GeZi.Providers;
using GeZi.Providers.Shared;

namespace GeZi.Web;

public sealed class DownloadJob
{
    public string Id { get; set; }
    public string Name { get; set; }
    public string PanKind { get; set; }
    public string DestDir { get; set; }
    public long Size { get; set; }
    public long Downloaded { get; set; }
    public double Speed { get; set; }
    public double Percent { get; set; }
    public int ActiveChunks { get; set; }
    public string Status { get; set; } = "queued";
    public string Phase { get; set; } = "";
    public string Error { get; set; } = "";
    public long CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    internal IDownload Download;
    internal CancellationTokenSource Cts;
    internal IPanProvider Provider;
    internal string AccountId;
    internal Action UnsubscribeCredential;
    internal List<string> StoredIds = new();

    public object ToDto() => new
    {
        id = Id,
        name = Name,
        panKind = PanKind,
        destDir = DestDir,
        size = Size,
        downloaded = Downloaded,
        speed = Speed,
        percent = Percent,
        activeChunks = ActiveChunks,
        status = Status,
        phase = Phase,
        error = Error,
        createdAt = CreatedAt,
    };
}

public sealed class DownloadManager
{
    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly GeZiState _state;

    public DownloadManager(GeZiState state)
    {
        _state = state;
    }

    /// <summary>
    /// 创建 provider 并挂凭据续期回写：内部刷新事件触发时立即取快照
    /// 回写 GeZiState（无变化不写盘）。返回退订动作，provider 释放前调用。
    /// </summary>
    private IPanProvider CreateProvider(PanKind kind, AccountRecord account, out Action unsubscribe)
    {
        var provider = PanProviderRegistry.Create(kind,
            account == null ? new PanCredential() : account.ToCredential());
        unsubscribe = () => { };
        if (account != null && _state != null)
        {
            string accountId = account.Id;
            unsubscribe = CredentialSnapshot.SubscribeChanged(provider,
                () => PersistCredential(accountId, provider));
        }
        return provider;
    }

    /// <summary>取 provider 当前凭据快照回写；失败只记日志不影响主流程。</summary>
    private void PersistCredential(string accountId, IPanProvider provider)
    {
        try
        {
            if (_state == null || string.IsNullOrEmpty(accountId) || provider == null)
                return;
            _state.UpdateCredential(accountId, CredentialSnapshot.FromProvider(provider));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[DownloadManager] 凭据回写失败 account={accountId}：{ex.Message}");
        }
    }

    public static string DownloadRoot
    {
        get
        {
            string root = Path.GetFullPath(
                Environment.GetEnvironmentVariable("GEZI_DOWNLOAD_ROOT") ?? "/downloads");
            Directory.CreateDirectory(root);
            return root;
        }
    }

    public static string ResolveDownloadPath(string relative)
    {
        string root = DownloadRoot;
        string full;
        try
        {
            full = string.IsNullOrWhiteSpace(relative)
                ? root
                : Path.GetFullPath(Path.Combine(root, relative.TrimStart('/')));
        }
        catch
        {
            throw new ArgumentException("下载目录不合法");
        }
        if (full != root && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("禁止访问下载目录之外的路径");
        return full;
    }

    public List<object> ListJobs()
    {
        return _jobs.Values.OrderByDescending(j => j.CreatedAt)
            .Select(j => (object)j.ToDto()).ToList();
    }

    public DownloadJob GetJob(string id)
        => _jobs.TryGetValue(id, out var job) ? job : null;

    public async Task<object> ParseShareAsync(string text, string passcode, AccountRecord account,
        bool recursive = true)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("请粘贴分享链接或分享文案");

        var shareRef = PanUrlParser.Parse(text);
        if (shareRef == null)
            throw new ArgumentException("无法识别分享链接，请检查是否包含夸克 / UC / 阿里云盘 / 迅雷云盘分享地址");

        if (!string.IsNullOrWhiteSpace(passcode))
            shareRef.Passcode = passcode.Trim();

        var provider = CreateProvider(shareRef.Kind, account, out var unsubscribe);
        try
        {
            if (!provider.IsLoggedIn)
                throw new InvalidOperationException($"尚未登录 {provider.DisplayName}，请先在「账号管理」中添加登录凭据");

            string rootFid = shareRef.StartFid ?? "0";
            List<object> entries;
            bool truncated = false;
            string truncateReason = "";
            var errors = new List<object>();

            if (recursive)
            {
                var tree = await ShareTreeExpander.ExpandAsync(provider, shareRef, rootFid)
                    .ConfigureAwait(false);
                truncated = tree.Truncated;
                truncateReason = tree.TruncateReason;
                entries = tree.Entries.Select(t => EntryDto(t.Entry, t.RelativePath, t.Depth)).ToList();
                errors = tree.Errors.Select(e => (object)new
                {
                    relativePath = e.RelativePath,
                    error = e.Error,
                }).ToList();
            }
            else
            {
                var flat = await provider.ListShareAsync(shareRef, rootFid).ConfigureAwait(false);
                entries = flat.Select(e => EntryDto(e, e.Name, 0)).ToList();
            }

            return new
            {
                share = new
                {
                    kind = shareRef.Kind.ToString(),
                    kindName = PanUrlParser.DisplayNameOf(shareRef.Kind),
                    shareId = shareRef.ShareId,
                    passcode = shareRef.Passcode,
                    startFid = shareRef.StartFid,
                    rawUrl = shareRef.RawUrl,
                },
                entries,
                recursive,
                truncated,
                truncateReason,
                errors,
            };
        }
        finally
        {
            // 解析过程中发生的续期（__puus 刷新、token 轮换、captcha 更新）回写
            if (account != null)
                PersistCredential(account.Id, provider);
            unsubscribe();
            provider.Dispose();
        }
    }

    private static object EntryDto(PanFileEntry e, string relativePath, int depth) => new
    {
        fid = e.Fid,
        name = e.Name,
        size = e.Size,
        isDir = e.IsDir,
        token = e.Token,
        md5 = e.Md5,
        relativePath,
        depth,
    };

    public async Task<List<object>> StartDownloadsAsync(
        PanShareRef shareRef,
        List<PanFileEntry> files,
        AccountRecord account,
        string relativeDir,
        int? chunkCountOverride)
    {
        if (shareRef == null || files == null || files.Count == 0)
            throw new ArgumentException("没有选中的文件");
        if (account == null)
            throw new InvalidOperationException("请先选择一个已登录账号");

        string destDir = ResolveDownloadPath(relativeDir);
        var provider = CreateProvider(shareRef.Kind, account, out var unsubscribe);
        if (!provider.IsLoggedIn)
        {
            unsubscribe();
            provider.Dispose();
            throw new InvalidOperationException($"账号 {account.Label} 的登录态不可用，请重新填写凭据");
        }

        IReadOnlyList<DownloadLink> links;
        try
        {
            links = await provider.GetShareDownloadLinksAsync(shareRef, files).ConfigureAwait(false);
        }
        catch
        {
            // 取链失败前也可能已发生 token 轮换，先回写再释放
            PersistCredential(account.Id, provider);
            unsubscribe();
            provider.Dispose();
            throw;
        }
        // 取链过程中的续期回写（阿里轮换、夸克 __puus、迅雷 captcha）
        PersistCredential(account.Id, provider);

        // fid -> 相对路径队列（同 fid 多次出现时按顺序消费）
        var relByFid = new Dictionary<string, Queue<string>>();
        foreach (var f in files)
        {
            if (string.IsNullOrEmpty(f.Fid) || string.IsNullOrEmpty(f.RelativePath))
                continue;
            if (!relByFid.TryGetValue(f.Fid, out var q))
                relByFid[f.Fid] = q = new Queue<string>();
            q.Enqueue(f.RelativePath);
        }

        var created = new List<object>();
        foreach (var link in links)
        {
            if (string.IsNullOrEmpty(link.DownloadUrl))
                continue;

            string id = Guid.NewGuid().ToString("N");
            string safeName = SanitizeFileName(string.IsNullOrEmpty(link.Name) ? id : link.Name);

            // 递归解析的相对路径 -> 保持目录结构落盘（逐段清洗 + 穿越校验）
            string relPath = null;
            if (!string.IsNullOrEmpty(link.Fid)
                && relByFid.TryGetValue(link.Fid, out var relQueue) && relQueue.Count > 0)
                relPath = relQueue.Dequeue();
            string subDir = RelativeDirOf(relPath);
            string jobDestDir = destDir;
            string jobDestDisplay = relativeDir ?? "";
            if (!string.IsNullOrEmpty(subDir))
            {
                jobDestDir = ResolveDownloadPath(
                    string.IsNullOrEmpty(relativeDir) ? subDir : relativeDir.TrimEnd('/') + "/" + subDir);
                jobDestDisplay = string.IsNullOrEmpty(relativeDir)
                    ? subDir
                    : relativeDir.TrimEnd('/') + "/" + subDir;
            }
            Directory.CreateDirectory(jobDestDir);

            var job = new DownloadJob
            {
                Id = id,
                Name = safeName,
                PanKind = shareRef.Kind.ToString(),
                DestDir = jobDestDisplay,
                Size = link.Size,
                Status = "queued",
                Provider = provider,
                AccountId = account.Id,
                Cts = new CancellationTokenSource(),
            };
            if (!string.IsNullOrEmpty(link.StoredId))
                job.StoredIds.Add(link.StoredId);

            int chunks = chunkCountOverride.HasValue && chunkCountOverride.Value > 0
                ? Math.Clamp(chunkCountOverride.Value, 1, 4096)
                : ChooseChunkCount(link.Size);

            var cfg = new DownloadConfiguration
            {
                ChunkCount = chunks,
                CheckDiskSizeBeforeDownload = true,
                StorageMode = StorageMode.Shared,
                MaxTryAgainOnFailover = 2,
            };
            if (!string.IsNullOrEmpty(link.Sha256)) cfg.ExpectedSha256 = link.Sha256;
            if (!string.IsNullOrEmpty(link.Sha1)) cfg.ExpectedSha1 = link.Sha1;
            if (!string.IsNullOrEmpty(link.Md5)) cfg.ExpectedMd5 = link.Md5;

            var dl = DownloadBuilder.New()
                .WithUrl(link.DownloadUrl)
                .WithDirectory(jobDestDir)
                .WithFileName(safeName)
                .WithConfiguration(cfg)
                .Build();

            dl.DownloadProgressChanged += (_, e) =>
            {
                job.Downloaded = e.ReceivedBytesSize;
                job.Size = e.TotalBytesToReceive > 0 ? e.TotalBytesToReceive : job.Size;
                job.Speed = e.DisplaySpeed > 0 ? e.DisplaySpeed : e.BytesPerSecondSpeed;
                job.Percent = e.ProgressPercentage;
                job.ActiveChunks = e.ActiveChunks;
                job.Phase = e.Phase ?? "";
                job.Status = "downloading";
            };
            dl.DownloadFileCompleted += (_, e) =>
            {
                if (e.Cancelled)
                {
                    job.Status = "cancelled";
                }
                else if (e.Error != null)
                {
                    job.Status = "error";
                    job.Error = e.Error.Message;
                }
                else
                {
                    job.Status = "completed";
                    job.Percent = 100;
                    job.Downloaded = job.Size;
                    job.Speed = 0;
                    job.Phase = "";
                }
            };
            job.Download = dl;
            _jobs[id] = job;
            created.Add(job.ToDto());

            _ = RunJobAsync(job, dl);
        }

        if (created.Count == 0)
        {
            unsubscribe();
            provider.Dispose();
        }
        else
        {
            // 多个任务共享同一 provider：最后一个任务结束时才退订+释放，
            // 否则先完成的任务会把还在用的 provider Dispose 掉
            int remaining = created.Count;
            foreach (var job in _jobs.Values.Where(j => j.Provider == provider && j.UnsubscribeCredential == null))
            {
                job.UnsubscribeCredential = () =>
                {
                    if (Interlocked.Decrement(ref remaining) == 0)
                    {
                        unsubscribe();
                        provider.Dispose();
                    }
                };
            }
        }
        return created;
    }

    private async Task RunJobAsync(DownloadJob job, IDownload dl)
    {
        try
        {
            await dl.StartAsync(job.Cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            job.Status = "cancelled";
        }
        catch (Exception ex)
        {
            job.Status = "error";
            job.Error = ex.Message;
        }
        finally
        {
            if (job.Status == "completed" && job.StoredIds.Count > 0)
            {
                try { await job.Provider.CleanupStoredAsync(job.StoredIds).ConfigureAwait(false); }
                catch { /* 清理失败不影响已下载文件 */ }
            }
            // 清理转存过程中发生的续期也回写
            PersistCredential(job.AccountId, job.Provider);
            job.Cts.Dispose();
            if (job.UnsubscribeCredential != null)
                job.UnsubscribeCredential();
            else
                job.Provider.Dispose();
        }
    }

    public bool Pause(string id)
    {
        var job = GetJob(id);
        if (job?.Download == null) return false;
        job.Download.Pause();
        job.Status = "paused";
        return true;
    }

    public bool Resume(string id)
    {
        var job = GetJob(id);
        if (job?.Download == null) return false;
        job.Download.Resume();
        job.Status = "downloading";
        return true;
    }

    public bool Cancel(string id)
    {
        var job = GetJob(id);
        if (job?.Download == null) return false;
        job.Download.Stop();
        job.Status = "cancelled";
        return true;
    }

    private static int ChooseChunkCount(long size)
    {
        if (size <= 0) return 16;
        long mb = size / (1024 * 1024);
        if (mb < 4) return 4;
        if (mb < 32) return 16;
        if (mb < 256) return 64;
        if (mb < 2048) return 128;
        return 256;
    }

    private static string SanitizeFileName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Replace("/", "_").Replace("\\", "_").Trim();
        return string.IsNullOrWhiteSpace(name) ? "download" : name;
    }

    /// <summary>
    /// 相对路径的目录部分，逐段清洗：非法字符替换、"." / ".." 段丢弃
    /// （防路径穿越，最终仍经 ResolveDownloadPath 做根目录校验）、
    /// 保留名与超长段走 PathUtil。无目录返回空串。
    /// </summary>
    internal static string RelativeDirOf(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return "";
        string[] segs = relativePath.Replace('\\', '/').Split('/');
        if (segs.Length <= 1)
            return "";
        var clean = new List<string>();
        for (int i = 0; i < segs.Length - 1; i++)
        {
            string seg = segs[i].Trim();
            if (seg.Length == 0 || seg == "." || seg == "..")
                continue;
            clean.Add(PathUtil.SanitizeFileName(seg));
        }
        return string.Join("/", clean);
    }
}
