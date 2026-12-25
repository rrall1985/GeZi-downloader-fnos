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

    public async Task<object> ParseShareAsync(string text, string passcode, AccountRecord account)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("请粘贴分享链接或分享文案");

        var shareRef = PanUrlParser.Parse(text);
        if (shareRef == null)
            throw new ArgumentException("无法识别分享链接，请检查是否包含夸克 / UC / 阿里云盘 / 迅雷云盘分享地址");

        if (!string.IsNullOrWhiteSpace(passcode))
            shareRef.Passcode = passcode.Trim();

        using var provider = PanProviderRegistry.Create(shareRef.Kind,
            account == null ? new PanCredential() : account.ToCredential());
        if (!provider.IsLoggedIn)
            throw new InvalidOperationException($"尚未登录 {provider.DisplayName}，请先在「账号管理」中添加登录凭据");

        var entries = await provider.ListShareAsync(shareRef, shareRef.StartFid ?? "0").ConfigureAwait(false);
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
            entries = entries.Select(e => new
            {
                fid = e.Fid,
                name = e.Name,
                size = e.Size,
                isDir = e.IsDir,
                token = e.Token,
                md5 = e.Md5,
            }).ToList(),
        };
    }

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
        var provider = PanProviderRegistry.Create(shareRef.Kind, account.ToCredential());
        if (!provider.IsLoggedIn)
        {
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
            provider.Dispose();
            throw;
        }

        var created = new List<object>();
        foreach (var link in links)
        {
            if (string.IsNullOrEmpty(link.DownloadUrl))
                continue;

            string id = Guid.NewGuid().ToString("N");
            string safeName = SanitizeFileName(string.IsNullOrEmpty(link.Name) ? id : link.Name);
            var job = new DownloadJob
            {
                Id = id,
                Name = safeName,
                PanKind = shareRef.Kind.ToString(),
                DestDir = relativeDir ?? "",
                Size = link.Size,
                Status = "queued",
                Provider = provider,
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
                .WithDirectory(destDir)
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
            provider.Dispose();
        return created;
    }

    private static async Task RunJobAsync(DownloadJob job, IDownload dl)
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
            job.Cts.Dispose();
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
}
