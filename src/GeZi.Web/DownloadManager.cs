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
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Transport;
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

    /// <summary>公平调度当前下发的在飞连接配额（0 = 未在跑/未分配）。</summary>
    public int AllocatedChunks { get; set; }

    /// <summary>
    /// 完成校验状态："" 未完成 / "size" 大小校验通过 /
    /// "hash" 哈希校验通过（设置开启且接口给了哈希）/
    /// "failed" 校验失败（任务同时置 error）。
    /// </summary>
    public string VerifyState { get; set; } = "";
    public string VerifyMessage { get; set; } = "";
    /// <summary>引擎提示（限速/恢复/长度不符等，上游 v2.5.0 Notice 接线）。</summary>
    public string NoticeText { get; set; } = "";

    public string Status { get; set; } = "queued";
    public string Phase { get; set; } = "";
    public string Error { get; set; } = "";
    public long CreatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long FinishedAt { get; set; }

    // 持久化/恢复所需（不含凭据与直链）
    /// <summary>来源："share" 分享下载 / "own" 我的网盘（续传取链方式不同）。</summary>
    internal string SourceKind = "share";
    internal string RelativePath = "";
    internal string ShareId = "";
    internal string SharePasscode = "";
    internal string ShareStartFid = "0";
    internal string FileFid = "";
    internal string FileToken = "";
    internal string FileMd5 = "";
    internal string FileSha256 = "";

    /// <summary>DTO 速度/ETA 的滑动窗口平滑（与 Downloaded 同源，见 SpeedWindow）。</summary>
    internal readonly SpeedWindow SpeedWin = new();
    internal int ChunkCount;
    internal DownloadConfiguration Config;
    internal volatile bool Started;
    internal volatile bool PauseRequested;
    internal long LastPersistAt;

    internal IDownload Download;
    internal CancellationTokenSource Cts;
    internal IPanProvider Provider;
    internal string AccountId;
    internal Action UnsubscribeCredential;
    internal List<string> StoredIds = new();

    public object ToDto()
    {
        // NAS 完整路径（宿主机视角，GEZI_DOWNLOAD_ROOT_HOST 注入）+ 预览可用性，
        // 供任务行「路径 / 预览」按钮；路径解析失败时给空串，不拖垮列表接口。
        string fullPath = "";
        string dirPath = "";
        bool fileExists = false;
        if (DownloadManager.TryResolveJobPath(this, out string containerPath, out _))
        {
            fileExists = File.Exists(containerPath);
            fullPath = DownloadManager.ToDisplayPath(containerPath);
            dirPath = DownloadManager.ToDisplayPath(Path.GetDirectoryName(containerPath));
        }
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool running = Status == "downloading";
        // 速度以滑动窗口为准（停滞自动衰减）；窗口尚无数据时退回引擎值
        double speed = running ? SpeedWin.BpsAt(nowMs) : 0;
        if (running && speed <= 0)
            speed = Speed;
        long etaSeconds = Status == "completed" ? 0
            : running ? SpeedWin.EtaSeconds(Downloaded, Size, nowMs) : -1;
        double percent = Size > 0
            ? Math.Clamp(Downloaded * 100.0 / Size, 0, 100)
            : Math.Clamp(Percent, 0, 100);
        if (Status == "completed")
            percent = 100;
        return new
        {
            id = Id,
            name = Name,
            panKind = PanKind,
            destDir = DestDir,
            size = Size,
            downloaded = Downloaded,
            speed,
            etaSeconds,
            percent,
            activeChunks = ActiveChunks,
            allocatedChunks = AllocatedChunks,
            verifyState = VerifyState,
            verifyMessage = VerifyMessage,
            status = Status,
            phase = Phase,
            error = Error,
            notice = NoticeText,
            createdAt = CreatedAt,
            finishedAt = FinishedAt,
            relativePath = RelativePath,
            sourceKind = SourceKind,
            resumable = Status is "pending" or "paused" or "error",
            fullPath,
            dirPath,
            fileExists,
            previewable = DownloadManager.IsPreviewableVideo(Name),
        };
    }
}

public sealed partial class DownloadManager
{
    private readonly ConcurrentDictionary<string, DownloadJob> _jobs = new();
    private readonly GeZiState _state;

    // 同时下载闸门：轮询式，设置改上限立即对排队任务生效
    private readonly object _gateLock = new();
    private int _running;

    public DownloadManager(GeZiState state)
    {
        _state = state;
        try { _state?.GetSettings().ApplyToRuntime(); } catch { }
        RestoreJobs();
    }

    public GeZiSettings Settings => _state?.GetSettings() ?? new GeZiSettings();

    /// <summary>设置变更后调用：代理/限速/调度档位立即注入运行时。</summary>
    public void ApplySettings()
    {
        var s = Settings;
        s.ApplyToRuntime();
        // 在跑任务的限速配置同步（触发引擎全局令牌桶变更）
        foreach (var job in _jobs.Values)
        {
            if (job.Config != null && job.Status is "downloading" or "queued" or "paused")
            {
                try { job.Config.MaximumBytesPerSecond = s.MaxBytesPerSecond; } catch { }
            }
        }
        DownloadConfiguration.SetGlobalRateLimit(s.MaxBytesPerSecond);
        // 并发设置变更立即对在跑任务再平衡（配额动态下发）
        RebalanceConnections();
    }

    /// <summary>
    /// 重启恢复：终态任务作为历史；下载中/排队被中断的恢复为 pending
    /// （待续传），已暂停保持 paused。账号已删/目标文件缺失给出明确提示，
    /// 不崩溃。自动续传由设置 AutoResume 控制（Program 启动时触发）。
    /// </summary>
    private void RestoreJobs()
    {
        if (_state == null) return;
        List<PersistedJob> persisted;
        try { persisted = _state.ListJobs(); }
        catch { return; }
        foreach (var pj in persisted)
        {
            string status = PersistedJob.StatusAfterRestart(pj.Status);
            var job = new DownloadJob
            {
                Id = pj.Id,
                Name = pj.Name,
                PanKind = pj.PanKind,
                DestDir = pj.DestDir,
                Size = pj.Size,
                Downloaded = pj.Downloaded,
                Percent = pj.Percent,
                Status = status,
                Phase = pj.Phase ?? "",
                Error = pj.Error ?? "",
                CreatedAt = pj.CreatedAt,
                FinishedAt = pj.FinishedAt,
                AccountId = pj.AccountId,
                SourceKind = pj.SourceKind == "own" ? "own" : "share",
                RelativePath = pj.RelativePath ?? "",
                ShareId = pj.ShareId ?? "",
                SharePasscode = pj.PlainPasscode(),
                ShareStartFid = string.IsNullOrEmpty(pj.ShareStartFid) ? "0" : pj.ShareStartFid,
                FileFid = pj.FileFid ?? "",
                FileToken = pj.PlainFileToken(),
                FileMd5 = pj.FileMd5 ?? "",
                FileSha256 = pj.FileSha256 ?? "",
                ChunkCount = pj.ChunkCount,
                StoredIds = new List<string>(pj.StoredIds ?? new List<string>()),
                Cts = new CancellationTokenSource(),
            };
            if (status is "pending" or "paused")
            {
                job.Speed = 0;
                job.Phase = status == "pending" ? "服务重启中断，等待续传" : "已暂停 · 可继续";
                if (_state.FindAccount(job.AccountId) == null)
                    job.Error = "原账号已删除，无法续传（可删除此任务）";
                else if (job.SourceKind == "own")
                {
                    // 我的网盘任务凭 FileFid 重新取链，不要求 ShareId
                    if (string.IsNullOrEmpty(job.FileFid))
                        job.Error = "缺少文件信息，无法续传（可删除此任务）";
                }
                else if (string.IsNullOrEmpty(job.ShareId) || string.IsNullOrEmpty(job.FileFid))
                    job.Error = "缺少分享信息，无法续传（可删除此任务）";
            }
            if (status == "completed")
            {
                try
                {
                    string file = Path.Combine(ResolveDownloadPath(job.DestDir), job.Name);
                    if (!File.Exists(file))
                        job.Phase = "目标文件已不存在";
                }
                catch { job.Phase = "目标路径不可用"; }
            }
            _jobs[job.Id] = job;
            if (status != pj.Status)
                PersistJob(job, force: true);
        }
    }

    /// <summary>
    /// 任务持久化：状态变化 force 立即写；进度快照节流 3 秒一次，
    /// 崩溃最多丢最后几秒进度显示，任务本身不丢。
    /// </summary>
    internal void PersistJob(DownloadJob job, bool force = false)
    {
        if (_state == null || job == null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!force && now - job.LastPersistAt < 3000) return;
        job.LastPersistAt = now;
        try
        {
            var pj = new PersistedJob
            {
                Id = job.Id,
                Name = job.Name,
                PanKind = job.PanKind,
                AccountId = job.AccountId ?? "",
                SourceKind = job.SourceKind == "own" ? "own" : "share",
                DestDir = job.DestDir ?? "",
                RelativePath = job.RelativePath ?? "",
                Size = job.Size,
                Downloaded = job.Downloaded,
                Percent = job.Percent,
                Status = job.Status,
                Phase = job.Phase ?? "",
                Error = job.Error ?? "",
                CreatedAt = job.CreatedAt,
                FinishedAt = job.FinishedAt,
                ShareId = job.ShareId ?? "",
                ShareStartFid = job.ShareStartFid ?? "0",
                FileFid = job.FileFid ?? "",
                FileMd5 = job.FileMd5 ?? "",
                FileSha256 = job.FileSha256 ?? "",
                StoredIds = new List<string>(job.StoredIds ?? new List<string>()),
                ChunkCount = job.ChunkCount,
            };
            pj.SetPasscode(job.SharePasscode);
            pj.SetFileToken(job.FileToken);
            _state.UpsertJob(pj);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[DownloadManager] 任务持久化失败 id={job.Id}：{ex.Message}");
        }
    }

    private async Task AcquireSlotAsync(DownloadJob job)
    {
        while (true)
        {
            job.Cts.Token.ThrowIfCancellationRequested();
            lock (_gateLock)
            {
                int limit = Math.Clamp(Settings.MaxConcurrentTasks, 1, 16);
                if (!job.PauseRequested && _running < limit)
                {
                    _running++;
                    return;
                }
            }
            await Task.Delay(300, job.Cts.Token).ConfigureAwait(false);
        }
    }

    private void ReleaseSlot()
    {
        lock (_gateLock) { if (_running > 0) _running--; }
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

    /// <summary>
    /// 全部可保存根：默认下载根 + 已授权且容器内已挂载的 NAS 目录
    /// （见 DownloadRoots）。每次现读环境变量/文件系统。
    /// </summary>
    public static List<DownloadRootInfo> Roots
        => DownloadRoots.GetRoots(DownloadRoot, DownloadRootDisplay);

    /// <summary>
    /// 解析保存目录存储值（旧相对路径 / "@&lt;rootId&gt;/相对" / NAS 显示
    /// 路径）为容器内真实绝对路径，锁在对应根内（穿越与符号链接逃逸
    /// 一律拒绝）。设置 DownloadSubdir 与任务 DestDir 共用此入口，
    /// 旧任务的相对 DestDir 行为不变。
    /// </summary>
    public static string ResolveDownloadPath(string relative)
        => DownloadRoots.ResolveStoredPath(relative, Roots);

    /// <summary>
    /// 宿主机视角的下载根（compose 用 TRIM_DATA_SHARE_PATHS 注入
    /// GEZI_DOWNLOAD_ROOT_HOST），仅用于界面显示 NAS 完整路径；
    /// 未注入时回退容器内路径。多共享路径以 ':' 分隔时取第一段。
    /// </summary>
    public static string DownloadRootDisplay
    {
        get
        {
            string host = Environment.GetEnvironmentVariable("GEZI_DOWNLOAD_ROOT_HOST");
            if (!string.IsNullOrWhiteSpace(host))
            {
                string first = host.Split(':')[0].Trim();
                if (first.Length > 0)
                    return first.TrimEnd('/');
            }
            return DownloadRoot;
        }
    }

    /// <summary>容器内绝对路径 -> NAS 显示路径（按所属根换宿主机前缀）。</summary>
    internal static string ToDisplayPath(string containerPath)
        => string.IsNullOrEmpty(containerPath)
            ? ""
            : DownloadRoots.ToDisplayContainerPath(containerPath, Roots);

    /// <summary>
    /// 解析任务文件在容器内的绝对路径，带穿越防护：
    /// DestDir 必须落在所属保存根内、Name 必须是纯文件名、
    /// 最终路径（含符号链接目标）不得逃出所属根。
    /// </summary>
    internal static bool TryResolveJobPath(DownloadJob job, out string fullPath, out string error)
    {
        fullPath = "";
        error = "";
        if (job == null) { error = "任务不存在"; return false; }
        string name = job.Name ?? "";
        if (name.Length == 0 || name != Path.GetFileName(name)
            || name.Contains('/') || name.Contains('\\')
            || name == "." || name == "..")
        {
            error = "任务文件名不合法";
            return false;
        }
        string dir;
        string root;
        try
        {
            dir = ResolveDownloadPath(job.DestDir);
            // 任务所属根的真实路径：文件与链接目标都必须锁在此根内
            var roots = Roots;
            var (rootId, _) = DownloadRoots.NormalizeInput(job.DestDir, roots);
            var rootInfo = DownloadRoots.Find(roots, rootId);
            root = rootInfo == null
                ? ""
                : DownloadDirBrowser.RealPath(rootInfo.ContainerPath);
            if (root.Length == 0)
                root = Path.GetFullPath(rootInfo?.ContainerPath ?? DownloadRoot);
        }
        catch (Exception ex) { error = ex.Message; return false; }
        string full = Path.GetFullPath(Path.Combine(dir, name));
        if (!DownloadDirBrowser.IsUnderRoot(root, full))
        {
            error = "禁止访问保存目录之外的路径";
            return false;
        }
        // 符号链接逃逸：链接目标也必须在所属根内
        try
        {
            var info = new FileInfo(full);
            if (info.LinkTarget != null)
            {
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                string targetPath = target?.FullName ?? "";
                if (targetPath.Length == 0
                    || !DownloadDirBrowser.IsUnderRoot(root, targetPath))
                {
                    error = "禁止访问保存目录之外的路径";
                    return false;
                }
                full = targetPath;
            }
        }
        catch (Exception ex) { error = "目标路径不可用：" + ex.Message; return false; }
        fullPath = full;
        return true;
    }

    /// <summary>浏览器可直接播放的视频扩展名（mkv 视浏览器解码能力，可能需下载）。</summary>
    internal static bool IsPreviewableVideo(string name)
    {
        string ext = Path.GetExtension(name ?? "").ToLowerInvariant();
        return ext is ".mp4" or ".m4v" or ".webm" or ".mov" or ".mkv" or ".ogv";
    }

    internal static string PreviewContentType(string name)
        => Path.GetExtension(name ?? "").ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".ogv" => "video/ogg",
            _ => "application/octet-stream",
        };

    public List<object> ListJobs()
    {
        return _jobs.Values.OrderByDescending(j => j.CreatedAt)
            .Select(j => (object)j.ToDto()).ToList();
    }

    public int CountByStatus(params string[] statuses)
        => _jobs.Values.Count(j => statuses.Contains(j.Status));

    public DownloadJob GetJob(string id)
        => _jobs.TryGetValue(id, out var job) ? job : null;

    public async Task<object> ParseShareAsync(string text, string passcode, AccountRecord account,
        bool recursive = true)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("请粘贴分享链接或分享文案");

        var shareRef = PanUrlParser.Parse(text);
        if (shareRef == null)
            throw new ArgumentException("无法识别分享链接，请检查是否包含夸克 / UC / 阿里云盘 / 迅雷云盘 / 移动云盘 / 115网盘 / 天翼云盘 / PikPak 分享地址");

        if (!string.IsNullOrWhiteSpace(passcode))
            shareRef.Passcode = passcode.Trim();

        var outcome = await ParseShareRefAsync(shareRef, account, recursive)
            .ConfigureAwait(false);
        return new
        {
            share = ShareDto(shareRef),
            entries = outcome.Entries,
            recursive,
            truncated = outcome.Truncated,
            truncateReason = outcome.TruncateReason,
            errors = outcome.Errors,
        };
    }

    internal static object ShareDto(PanShareRef shareRef) => new
    {
        kind = shareRef.Kind.ToString(),
        kindName = PanUrlParser.DisplayNameOf(shareRef.Kind),
        shareId = shareRef.ShareId,
        passcode = shareRef.Passcode,
        startFid = shareRef.StartFid,
        rawUrl = shareRef.RawUrl,
    };

    /// <summary>一次分享解析的结果（单条与批量解析共用）。</summary>
    internal sealed class ShareParseOutcome
    {
        public List<object> Entries = new();
        public int FileCount;
        public bool Truncated;
        public string TruncateReason = "";
        public List<object> Errors = new();
    }

    /// <summary>
    /// 按已识别的 PanShareRef + 账号递归解析（批量导入复用）。
    /// account 可为 null（provider 未登录时抛中文错误）；凭据续期回写在此完成。
    /// 日志只记网盘/条目数，不记 shareId/提取码。
    /// </summary>
    internal async Task<ShareParseOutcome> ParseShareRefAsync(
        PanShareRef shareRef, AccountRecord account, bool recursive = true)
    {
        var provider = CreateProvider(shareRef.Kind, account, out var unsubscribe);
        try
        {
            if (!provider.IsLoggedIn)
                throw new InvalidOperationException($"尚未登录 {provider.DisplayName}，请先在「账号管理」中添加登录凭据");

            string rootFid = shareRef.StartFid ?? "0";
            var outcome = new ShareParseOutcome();

            if (recursive)
            {
                var tree = await ShareTreeExpander.ExpandAsync(provider, shareRef, rootFid)
                    .ConfigureAwait(false);
                outcome.Truncated = tree.Truncated;
                outcome.TruncateReason = tree.TruncateReason;
                outcome.Entries = tree.Entries
                    .Select(t => EntryDto(t.Entry, t.RelativePath, t.Depth)).ToList();
                outcome.FileCount = tree.Entries.Count(t => !t.Entry.IsDir);
                outcome.Errors = tree.Errors.Select(e => (object)new
                {
                    relativePath = e.RelativePath,
                    error = e.Error,
                }).ToList();
            }
            else
            {
                var flat = await provider.ListShareAsync(shareRef, rootFid).ConfigureAwait(false);
                outcome.Entries = flat.Select(e => EntryDto(e, e.Name, 0)).ToList();
                outcome.FileCount = flat.Count(e => !e.IsDir);
            }

            WebLog.Instance.Info("share",
                $"解析分享完成 kind={shareRef.Kind} entries={outcome.Entries.Count} files={outcome.FileCount} truncated={outcome.Truncated}");
            return outcome;
        }
        catch (Exception ex)
        {
            WebLog.Instance.Warn("share",
                $"解析分享失败 kind={shareRef.Kind} error={ex.Message}");
            throw;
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

    internal static object EntryDto(PanFileEntry e, string relativePath, int depth) => new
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

    /// <summary>分享下载建任务（行为与抽取公共核心前一致）。</summary>
    public Task<List<object>> StartDownloadsAsync(
        PanShareRef shareRef,
        List<PanFileEntry> files,
        AccountRecord account,
        string relativeDir,
        int? chunkCountOverride)
    {
        if (shareRef == null)
            throw new ArgumentException("没有选中的文件");
        return StartDownloadsCoreAsync(
            shareRef.Kind, "share", shareRef, files, account, relativeDir,
            chunkCountOverride,
            (provider, fs) => provider.GetShareDownloadLinksAsync(shareRef, fs));
    }

    /// <summary>我的网盘下载建任务：走 GetOwnDownloadLinksAsync，其余与分享共用。</summary>
    public Task<List<object>> StartOwnDownloadsAsync(
        List<PanFileEntry> files,
        AccountRecord account,
        string relativeDir,
        int? chunkCountOverride)
    {
        if (account == null)
            throw new InvalidOperationException("请先选择一个已登录账号");
        return StartDownloadsCoreAsync(
            account.Kind, "own", null, files, account, relativeDir,
            chunkCountOverride,
            (provider, fs) => provider.GetOwnDownloadLinksAsync(fs));
    }

    /// <summary>
    /// 建任务公共核心：取链（fetchLinks 区分分享/自有）→ 保持目录结构落盘 →
    /// 闸门排队 → 凭据续期回写。shareRef 仅分享来源非空（own 任务不存分享引用）。
    /// </summary>
    private async Task<List<object>> StartDownloadsCoreAsync(
        PanKind kind,
        string sourceKind,
        PanShareRef shareRef,
        List<PanFileEntry> files,
        AccountRecord account,
        string relativeDir,
        int? chunkCountOverride,
        Func<IPanProvider, List<PanFileEntry>, Task<IReadOnlyList<DownloadLink>>> fetchLinks)
    {
        if (files == null || files.Count == 0)
            throw new ArgumentException("没有选中的文件");
        if (account == null)
            throw new InvalidOperationException("请先选择一个已登录账号");

        if (string.IsNullOrWhiteSpace(relativeDir))
            relativeDir = Settings.DownloadSubdir;
        // 归一化为存储格式（旧相对 / "@<rootId>/相对"）：手填 NAS 显示
        // 路径在此映射到对应根，任务 DestDir 统一存存储格式；
        // 根已取消授权时在此明确报错，不静默改存默认根。
        var roots = Roots;
        var (destRootId, destRelative) =
            DownloadRoots.NormalizeInput(relativeDir, roots);
        if (DownloadRoots.Find(roots, destRootId) == null)
            throw DownloadRoots.RootUnavailable(destRootId);
        relativeDir = DownloadRoots.FormatStoredPath(destRootId, destRelative);
        string destDir = ResolveDownloadPath(relativeDir);
        var provider = CreateProvider(kind, account, out var unsubscribe);
        if (!provider.IsLoggedIn)
        {
            unsubscribe();
            provider.Dispose();
            throw new InvalidOperationException($"账号 {account.Label} 的登录态不可用，请重新填写凭据");
        }

        IReadOnlyList<DownloadLink> links;
        try
        {
            links = await fetchLinks(provider, files).ConfigureAwait(false);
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

        var fileByFid = new Dictionary<string, Queue<PanFileEntry>>();
        foreach (var f in files)
        {
            if (string.IsNullOrEmpty(f.Fid)) continue;
            if (!fileByFid.TryGetValue(f.Fid, out var fq))
                fileByFid[f.Fid] = fq = new Queue<PanFileEntry>();
            fq.Enqueue(f);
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

            PanFileEntry srcFile = null;
            if (!string.IsNullOrEmpty(link.Fid)
                && fileByFid.TryGetValue(link.Fid, out var fileQueue) && fileQueue.Count > 0)
                srcFile = fileQueue.Dequeue();

            var job = new DownloadJob
            {
                Id = id,
                Name = safeName,
                PanKind = kind.ToString(),
                DestDir = jobDestDisplay,
                Size = link.Size,
                Status = "queued",
                Provider = provider,
                AccountId = account.Id,
                Cts = new CancellationTokenSource(),
                SourceKind = sourceKind,
                RelativePath = relPath ?? "",
                ShareId = shareRef?.ShareId ?? "",
                SharePasscode = shareRef?.Passcode ?? "",
                ShareStartFid = shareRef?.StartFid ?? "0",
                FileFid = link.Fid ?? srcFile?.Fid ?? "",
                FileToken = srcFile?.Token ?? "",
                FileMd5 = link.Md5 ?? srcFile?.Md5 ?? "",
                FileSha256 = link.Sha256 ?? "",
            };
            if (!string.IsNullOrEmpty(link.StoredId))
                job.StoredIds.Add(link.StoredId);

            int chunks = ResolveChunkCount(kind, link.Size, chunkCountOverride);
            // 115 直链自带并发上限（c 参数），超过 403：建任务即封顶
            if (link.MaxConnections > 0)
                chunks = Math.Min(chunks, link.MaxConnections);
            job.ChunkCount = chunks;
            _jobs[id] = job;
            PersistJob(job, force: true);
            created.Add(job.ToDto());
            AttachDownload(job, link, jobDestDir, chunks);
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
        WebLog.Instance.Info("download",
            $"建任务 source={sourceKind} kind={kind} files={files.Count} created={created.Count} account={account.Id}");
        return created;
    }

    /// <summary>
    /// 连接数决策：单次覆盖 &gt; 设置默认值 &gt; 按大小自动，
    /// 再夹四网盘并发上限与全局并发天花板（设置页）。
    /// </summary>
    internal int ResolveChunkCount(PanKind kind, long size, int? overrideCount)
    {
        var settings = Settings;
        int chunks = overrideCount.HasValue && overrideCount.Value > 0
            ? overrideCount.Value
            : settings.DefaultChunkCount > 0
                ? settings.DefaultChunkCount
                : ChooseChunkCount(size);
        chunks = Math.Min(chunks, settings.PanConcurrencyFor(kind.ToString()));
        if (settings.GlobalConcurrency > 0)
            chunks = Math.Min(chunks, settings.GlobalConcurrency);
        return Math.Clamp(chunks, 1, 4096);
    }

    /// <summary>
    /// 给任务挂引擎下载：限速、.geziresume 断点续传（此前 Web 层未启用，
    /// 重启只能整份重下）、源文件指纹、哈希信任策略与设置一致。
    /// </summary>
    private void AttachDownload(DownloadJob job, DownloadLink link, string destDirAbs, int chunks)
    {
        var settings = Settings;
        if (!Enum.TryParse<PanKind>(job.PanKind, true, out var kind))
            kind = PanKind.Quark;
        var cfg = new DownloadConfiguration
        {
            ChunkCount = chunks,
            CheckDiskSizeBeforeDownload = true,
            StorageMode = StorageMode.Shared,
            MaxTryAgainOnFailover = 2,
            ResumeStore = FileResumeStore.Instance,
            SourceKey = job.Size + "|" + (int)kind + "|" + job.FileFid,
            TrustExpectedHash = DownloadSizing.TrustsExpectedHash((int)kind),
        };
        // 🚨 直链请求头（修 412）：此前 Web 层直建 DownloadConfiguration，
        // 从未填 RequestConfiguration，探测/分片只带默认 UA「GeZi/x.y.z」、
        // 无 Cookie/Referer/Origin —— 夸克/UC 直链有防盗链，缺账号 Cookie
        // 服务端直接回 412（LinkExporter 实测注释）。上游 WPF 走
        // FusionDownloader.BuildOptions + DownloadCookie 注入同一组头，
        // 这里按 PanKind 对齐。续传共用本方法，同样生效。
        // Cookie 只进内存中的请求配置：不落盘、不进 DTO、日志只记有无。
        string cookie = DownloadCookieFor(job, kind, link);
        ApplyPanHeaders(cfg, kind, cookie);
        // 115 续传重取链后直链 c 参数可能变小：并发再按新链封顶
        if (link.MaxConnections > 0 && cfg.ChunkCount > link.MaxConnections)
            cfg.ChunkCount = link.MaxConnections;
        if ((kind == PanKind.Quark || kind == PanKind.Uc || kind == PanKind.Pan115)
            && string.IsNullOrEmpty(cookie))
            WebLog.Instance.Warn("download",
                $"任务缺少账号 Cookie，直链可能被拒（412）id={job.Id} kind={kind}，请重新登录");
        if (PanClientProfile.For(kind).UseOpenSsl
            && !OpenSslChunkTransport.Instance.IsAvailable)
            WebLog.Instance.Warn("download",
                $"OpenSSL 通道不可用，UC 下载降级默认通道 id={job.Id}");
        if (settings.MaxBytesPerSecond > 0)
            cfg.MaximumBytesPerSecond = settings.MaxBytesPerSecond;
        DownloadConfiguration.SetGlobalRateLimit(settings.MaxBytesPerSecond);
        // 完成校验（0.0.11）：设置关（默认）= 快速校验（分片覆盖+大小，
        // 毫秒级）；开 = 全量哈希（SHA256 优先/MD5，期望值来自直链，
        // 续传重取链没给哈希时用任务记录里存的）。大小校验与
        // .geziresume 清理确认在 RunJobAsync 收尾统一做，两种模式都有。
        cfg.QuickVerify = !settings.VerifyHashOnComplete;
        string expectSha256 = !string.IsNullOrEmpty(link.Sha256) ? link.Sha256 : job.FileSha256;
        string expectMd5 = !string.IsNullOrEmpty(link.Md5) ? link.Md5 : job.FileMd5;
        if (!string.IsNullOrEmpty(expectSha256)) cfg.ExpectedSha256 = expectSha256;
        if (!string.IsNullOrEmpty(link.Sha1)) cfg.ExpectedSha1 = link.Sha1;
        if (!string.IsNullOrEmpty(expectMd5)) cfg.ExpectedMd5 = expectMd5;
        job.VerifyState = "";
        job.VerifyMessage = "";
        cfg.Notice = msg => { job.NoticeText = msg ?? ""; WebLog.Instance.Info("download", $"任务提示 id={job.Id} {msg}"); };
        job.SpeedWin.Reset();

        var dl = DownloadBuilder.New()
            .WithUrl(link.DownloadUrl)
            .WithDirectory(destDirAbs)
            .WithFileName(job.Name)
            .WithConfiguration(cfg)
            .Build();

        dl.DownloadProgressChanged += (_, e) =>
        {
            job.Downloaded = e.ReceivedBytesSize;
            job.Size = e.TotalBytesToReceive > 0 ? e.TotalBytesToReceive : job.Size;
            job.Speed = e.DisplaySpeed > 0 ? e.DisplaySpeed : e.BytesPerSecondSpeed;
            // DTO 速度/ETA 走滑动窗口（与 Downloaded 同源、停滞衰减）
            job.SpeedWin.Sample(job.Downloaded,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            job.Percent = job.Size > 0
                ? Math.Clamp(job.Downloaded * 100.0 / job.Size, 0, 100)
                : Math.Clamp(e.ProgressPercentage, 0, 100);
            job.ActiveChunks = e.ActiveChunks;
            job.Phase = e.Phase ?? "";
            if (!job.PauseRequested)
                job.Status = "downloading";
            PersistJob(job); // 节流快照
        };
        dl.DownloadFileCompleted += (_, e) =>
        {
            job.Speed = 0;
            job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (e.Cancelled)
            {
                job.Status = "cancelled";
            }
            else if (e.Error != null)
            {
                job.Status = "error";
                job.Error = ApiErrorText.DownloadError(e.Error);
                if (job.Error.Contains("校验"))
                {
                    job.VerifyState = "failed";
                    job.VerifyMessage = job.Error;
                }
            }
            else
            {
                job.Status = "completed";
                job.Percent = 100;
                job.Downloaded = job.Size;
                job.Phase = "";
                job.Error = "";
            }
            PersistJob(job, force: true);
            if (job.Status == "completed")
                WebLog.Instance.Info("download",
                    $"任务完成 id={job.Id} kind={job.PanKind} source={job.SourceKind} size={job.Size}");
            else if (job.Status == "error")
                WebLog.Instance.Warn("download",
                    $"任务失败 id={job.Id} kind={job.PanKind} source={job.SourceKind} error={job.Error}");
            else if (job.Status == "cancelled")
                WebLog.Instance.Info("download",
                    $"任务取消 id={job.Id} kind={job.PanKind} source={job.SourceKind}");
        };
        job.Config = cfg;
        job.Download = dl;
        job.Started = false;
        _ = RunJobAsync(job, dl);
    }

    /// <summary>
    /// 直链要带的 Cookie：夸克/UC 带账号 Cookie；115 优先取链下发的
    /// GuestCookie（path 绑定、CDN 只认这一条），没有才退回账号
    /// Cookie；阿里/迅雷/移动云盘/天翼/PikPak 是预签名直链，
    /// 明确不带 Cookie（天翼/PikPak/139 禁 Cookie/Authorization）。
    /// 账号 Cookie 优先读账号记录（取链后凭据续期已回写），记录为空
    /// 时退回 provider 当前快照兜底。返回值只许进请求头，
    /// 绝不记日志/落盘/进 DTO。
    /// </summary>
    private string DownloadCookieFor(DownloadJob job, PanKind kind, DownloadLink link = null)
    {
        if (kind == PanKind.Pan115 && !string.IsNullOrEmpty(link?.GuestCookie))
            return link.GuestCookie;
        if (kind != PanKind.Quark && kind != PanKind.Uc && kind != PanKind.Pan115)
            return "";
        try
        {
            var cred = _state?.FindAccount(job.AccountId)?.ToCredential();
            string cookie = kind == PanKind.Quark ? cred?.QuarkCookie
                : kind == PanKind.Uc ? cred?.UcCookie : cred?.Pan115Cookie;
            if (!string.IsNullOrEmpty(cookie))
                return cookie;
            var snap = CredentialSnapshot.FromProvider(job.Provider);
            return (kind == PanKind.Quark ? snap?.QuarkCookie
                : kind == PanKind.Uc ? snap?.UcCookie : snap?.Pan115Cookie) ?? "";
        }
        catch
        {
            // 取不到 Cookie 不阻断建任务：服务端若拒，错误文案会引导重新登录
            return "";
        }
    }

    // WebHeaderCollection 受限头：只能走 RequestConfiguration 强类型属性，
    // 直接 Headers[...] 赋值会抛 ArgumentException（Accept 同理，见
    // FusionDownloader.BuildOptions 的注释）。
    private static readonly HashSet<string> RestrictedHeaders =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Accept", "Connection", "Content-Length", "Content-Type", "Date",
            "Expect", "Host", "If-Modified-Since", "Proxy-Connection", "Range",
            "Referer", "Transfer-Encoding", "User-Agent",
            // 由本函数统一注入，不让公共头覆盖
            "Cookie", "Origin",
        };

    /// <summary>
    /// 按网盘档案给下载配置注入直链请求头，与上游
    /// FusionDownloader.BuildOptions 同口径：DownloadUserAgent / Referer /
    /// Origin / CommonHeaders（剔除 ForbiddenHeaders 与受限头）；
    /// 夸克/UC 填账号 Cookie、115 填 GuestCookie/账号 Cookie，
    /// 其余五家明确不填 Cookie/Authorization（PikPak 连 Referer/Origin
    /// 都不带，档案为空即不注入）；UC（UseOpenSsl）
    /// 切 OpenSslChunkTransport（原生库不可用时降级默认通道）。
    /// 纯函数（不读状态、不记日志），供 SelfTest 回归断言。
    /// </summary>
    internal static void ApplyPanHeaders(DownloadConfiguration cfg, PanKind kind, string cookie)
    {
        if (cfg == null) return;
        var profile = PanClientProfile.For(kind);
        var request = cfg.RequestConfiguration ?? new RequestConfiguration();
        cfg.RequestConfiguration = request;

        if (!string.IsNullOrEmpty(profile.DownloadUserAgent))
            request.UserAgent = profile.DownloadUserAgent;
        if (!string.IsNullOrEmpty(profile.Referer))
            request.Referer = profile.Referer;
        // 下载数据面 Accept 与取链的 application/json 不同，上游固定 */*
        request.Accept = "*/*";
        if (!string.IsNullOrEmpty(profile.Origin))
            request.Headers["Origin"] = profile.Origin;

        if (profile.CommonHeaders != null)
        {
            foreach (var kv in profile.CommonHeaders)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                if (profile.ForbiddenHeaders != null
                    && profile.ForbiddenHeaders.Contains(kv.Key)) continue;
                if (RestrictedHeaders.Contains(kv.Key)) continue;
                request.Headers[kv.Key] = kv.Value;
            }
        }

        if ((kind == PanKind.Quark || kind == PanKind.Uc || kind == PanKind.Pan115)
            && !string.IsNullOrEmpty(cookie))
            request.Headers["Cookie"] = cookie;
        else
            request.Headers.Remove("Cookie");
        // 预签名直链绝不带 Authorization（档案 ForbiddenHeaders 已声明，这里兜底剔除）
        if (profile.ForbiddenHeaders != null
            && profile.ForbiddenHeaders.Contains("Authorization"))
            request.Headers.Remove("Authorization");

        if (profile.UseOpenSsl && OpenSslChunkTransport.Instance.IsAvailable)
            cfg.Transport = OpenSslChunkTransport.Instance;
    }


    private async Task RunJobAsync(DownloadJob job, IDownload dl)
    {
        bool slotHeld = false;
        try
        {
            // 同时下载闸门：超限排队，暂停中的任务不占槽
            await AcquireSlotAsync(job).ConfigureAwait(false);
            slotHeld = true;
            job.Started = true;
            if (job.Status == "queued")
            {
                job.Status = "downloading";
                PersistJob(job, force: true);
            }
            // 新任务占槽：同网盘/全局配额重新均分（含本任务）
            RebalanceConnections();
            await dl.StartAsync(job.Cts.Token).ConfigureAwait(false);
            // 引擎以完成事件为准；若事件未到而 StartAsync 已返回，按现状收尾
            if (job.Status is "downloading" or "queued")
            {
                job.Status = job.Percent >= 100 ? "completed" : "error";
                if (job.Status == "error" && string.IsNullOrEmpty(job.Error))
                    job.Error = "下载中断";
                job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            // 完成审计：大小校验 + .geziresume 清理确认，假完成改判 error
            AuditCompletedJob(job);
        }
        catch (OperationCanceledException)
        {
            if (job.Status != "completed")
                job.Status = "cancelled";
            job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        catch (Exception ex)
        {
            if (job.Status != "completed")
            {
                job.Status = "error";
                job.Error = ApiErrorText.DownloadError(ex);
            }
            job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
        finally
        {
            if (slotHeld) ReleaseSlot();
            job.Speed = 0;
            job.SpeedWin.Reset();
            job.AllocatedChunks = 0;
            PersistJob(job, force: true);
            // 终态事件（前端通知轮询）+ 配额还给其余在跑任务
            RecordTerminalEvent(job);
            RebalanceConnections();
            if (job.Status == "completed" && job.StoredIds.Count > 0 && job.Provider != null)
            {
                try { await job.Provider.CleanupStoredAsync(job.StoredIds).ConfigureAwait(false); }
                catch { /* 清理失败不影响已下载文件 */ }
                job.StoredIds.Clear();
                PersistJob(job, force: true);
            }
            // 清理转存过程中发生的续期也回写
            PersistCredential(job.AccountId, job.Provider);
            job.Download = null;
            job.Config = null;
            if (job.UnsubscribeCredential != null)
            {
                var unsub = job.UnsubscribeCredential;
                job.UnsubscribeCredential = null;
                unsub();
            }
            else
            {
                job.Provider?.Dispose();
            }
            job.Provider = null;
        }
    }

    public bool Pause(string id)
    {
        var job = GetJob(id);
        if (job == null || job.Status is "completed" or "error" or "cancelled" or "pending")
            return false;
        job.PauseRequested = true;
        job.Download?.Pause();
        job.Status = "paused";
        job.Speed = 0;
        job.SpeedWin.Reset();
        PersistJob(job, force: true);
        // 暂停释放配额给其余在跑任务
        RebalanceConnections();
        return true;
    }

    /// <summary>
    /// 继续任务：在跑的暂停任务直接引擎 Resume；重启恢复的待续传/失败任务
    /// 重新取链后以同一任务 id 续传（.geziresume 断点接续）：
    /// 分享任务凭分享引用取链，我的网盘任务（SourceKind=own）凭 FileFid 取链。
    /// 返回 (ok, error)，error 可直接展示。
    /// </summary>
    public async Task<(bool ok, string error)> ResumeJobAsync(string id)
    {
        var job = GetJob(id);
        if (job == null) return (false, "任务不存在");
        if (job.Download != null)
        {
            job.PauseRequested = false;
            job.Download.Resume();
            job.Status = job.Started ? "downloading" : "queued";
            job.Error = "";
            job.SpeedWin.Reset();
            PersistJob(job, force: true);
            RebalanceConnections();
            return (true, "");
        }
        if (job.Status == "completed")
            return (false, "任务已完成");
        if (job.Status == "downloading" || job.Status == "queued")
            return (false, "任务已在运行");

        var account = _state?.FindAccount(job.AccountId);
        if (account == null)
        {
            job.Error = "原账号已删除，无法续传";
            PersistJob(job, force: true);
            return (false, job.Error);
        }
        bool isOwn = job.SourceKind == "own";
        if (isOwn ? string.IsNullOrEmpty(job.FileFid)
                  : string.IsNullOrEmpty(job.ShareId) || string.IsNullOrEmpty(job.FileFid))
        {
            job.Error = isOwn ? "缺少文件信息，无法续传" : "缺少分享信息，无法续传";
            PersistJob(job, force: true);
            return (false, job.Error);
        }
        if (!Enum.TryParse<PanKind>(job.PanKind, true, out var kind))
            kind = account.Kind;

        var shareRef = new PanShareRef
        {
            Kind = kind,
            ShareId = job.ShareId,
            Passcode = job.SharePasscode ?? "",
            StartFid = string.IsNullOrEmpty(job.ShareStartFid) ? "0" : job.ShareStartFid,
        };
        var entry = new PanFileEntry
        {
            Fid = job.FileFid,
            Name = job.Name,
            Size = job.Size,
            Token = job.FileToken,
            Md5 = job.FileMd5,
            RelativePath = job.RelativePath,
        };

        var provider = CreateProvider(kind, account, out var unsubscribe);
        try
        {
            if (!provider.IsLoggedIn)
            {
                unsubscribe();
                provider.Dispose();
                job.Error = "账号登录态不可用，请重新登录后再续传";
                PersistJob(job, force: true);
                return (false, job.Error);
            }
            var links = isOwn
                ? await provider.GetOwnDownloadLinksAsync(
                    new List<PanFileEntry> { entry }).ConfigureAwait(false)
                : await provider.GetShareDownloadLinksAsync(
                    shareRef, new List<PanFileEntry> { entry }).ConfigureAwait(false);
            PersistCredential(account.Id, provider);
            var link = links.FirstOrDefault(l => !string.IsNullOrEmpty(l.DownloadUrl));
            if (link == null)
            {
                unsubscribe();
                provider.Dispose();
                job.Status = "error";
                job.Error = isOwn
                    ? "文件已不存在或无法取链，无法续传"
                    : "分享已失效或文件不存在，无法续传";
                job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                PersistJob(job, force: true);
                return (false, job.Error);
            }
            if (!string.IsNullOrEmpty(link.StoredId)
                && !job.StoredIds.Contains(link.StoredId))
                job.StoredIds.Add(link.StoredId);
            if (link.Size > 0) job.Size = link.Size;

            string destDirAbs = ResolveDownloadPath(job.DestDir);
            Directory.CreateDirectory(destDirAbs);
            job.Provider = provider;
            job.Cts = new CancellationTokenSource();
            job.PauseRequested = false;
            job.Status = "queued";
            job.Error = "";
            job.Phase = "续传中";
            job.FinishedAt = 0;
            job.UnsubscribeCredential = () => { unsubscribe(); provider.Dispose(); };
            int chunks = ResolveChunkCount(kind, job.Size,
                job.ChunkCount > 0 ? job.ChunkCount : (int?)null);
            if (link.MaxConnections > 0)
                chunks = Math.Min(chunks, link.MaxConnections);
            job.ChunkCount = chunks;
            PersistJob(job, force: true);
            AttachDownload(job, link, destDirAbs, chunks);
            return (true, "");
        }
        catch (Exception ex)
        {
            PersistCredential(account.Id, provider);
            unsubscribe();
            provider.Dispose();
            job.Status = "error";
            job.Error = "续传取链失败：" + ApiErrorText.DownloadError(ex);
            job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            PersistJob(job, force: true);
            return (false, job.Error);
        }
    }

    /// <summary>一键继续全部待续传/已暂停任务，返回成功启动数。</summary>
    public async Task<int> ResumePendingAsync()
    {
        int started = 0;
        foreach (var job in _jobs.Values
                     .Where(j => j.Status is "pending" or "paused")
                     .OrderBy(j => j.CreatedAt).ToList())
        {
            var (ok, _) = await ResumeJobAsync(job.Id).ConfigureAwait(false);
            if (ok) started++;
        }
        return started;
    }

    public bool Cancel(string id)
    {
        var job = GetJob(id);
        if (job == null || job.Status is "completed" or "cancelled")
            return false;
        job.PauseRequested = false;
        bool neverStarted = job.Download == null;
        if (job.Download != null && job.Started)
        {
            try { job.Download.Stop(); } catch { }
        }
        try { job.Cts?.Cancel(); } catch { }
        job.Status = "cancelled";
        job.Speed = 0;
        job.SpeedWin.Reset();
        job.FinishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        PersistJob(job, force: true);
        // 从未启动的任务没有 RunJobAsync 收尾，事件在这里记；
        // 跑过的任务由 RunJobAsync finally 统一记，避免重复。
        if (neverStarted)
            RecordTerminalEvent(job);
        RebalanceConnections();
        return true;
    }

    /// <summary>删除任务记录（运行中任务需先取消），同步删持久化。</summary>
    public bool DeleteJob(string id)
    {
        var job = GetJob(id);
        if (job == null) return false;
        if (job.Status is "downloading" or "queued")
            return false;
        _jobs.TryRemove(id, out _);
        _state?.DeleteJob(id);
        return true;
    }

    /// <summary>清空已完成/失败/取消历史，返回删除条数。</summary>
    public int ClearFinished()
    {
        int n = 0;
        foreach (var job in _jobs.Values
                     .Where(j => j.Status is "completed" or "error" or "cancelled").ToList())
        {
            if (_jobs.TryRemove(job.Id, out _)) n++;
        }
        _state?.ClearFinishedJobs();
        return n;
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
