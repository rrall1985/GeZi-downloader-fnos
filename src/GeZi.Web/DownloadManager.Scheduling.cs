// GeZi Web — 多任务公平调度 / 完成事件 / 完成审计 / 批量操作（0.0.11）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Support;

namespace GeZi.Web;

/// <summary>任务终态事件（完成/失败/取消），供前端轮询做通知。</summary>
public sealed class TaskEvent
{
    public long Seq;
    public string JobId = "";
    public string Name = "";
    public string PanKind = "";
    /// <summary>completed / error / cancelled。</summary>
    public string Status = "";
    public string Error = "";
    public long AtMs;
    public long Size;

    public object ToDto() => new
    {
        seq = Seq,
        jobId = JobId,
        name = Name,
        panKind = PanKind,
        status = Status,
        error = Error,
        at = AtMs,
        size = Size,
    };
}

public sealed partial class DownloadManager
{
    // ── 完成事件环形缓冲（前端 after=seq 增量轮询） ──────────────────
    private readonly object _eventLock = new();
    private readonly List<TaskEvent> _events = new();
    private long _eventSeq;
    private const int MaxEvents = 200;

    /// <summary>
    /// 记录一条终态事件。调用点收敛在两处保证不重复：
    /// RunJobAsync finally（所有真正跑过的任务）与 Cancel 里
    /// 从未启动的任务（Download == null）。
    /// </summary>
    internal void RecordTerminalEvent(DownloadJob job)
    {
        if (job == null || job.Status is not ("completed" or "error" or "cancelled"))
            return;
        lock (_eventLock)
        {
            _events.Add(new TaskEvent
            {
                Seq = ++_eventSeq,
                JobId = job.Id,
                Name = job.Name,
                PanKind = job.PanKind,
                Status = job.Status,
                Error = job.Error ?? "",
                AtMs = job.FinishedAt > 0
                    ? job.FinishedAt
                    : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Size = job.Size,
            });
            if (_events.Count > MaxEvents)
                _events.RemoveRange(0, _events.Count - MaxEvents);
        }
    }

    /// <summary>增量拉事件：after = 上次拿到的 lastSeq（0 = 全部现存）。</summary>
    public (List<object> events, long lastSeq) ListEvents(long after, int limit)
    {
        lock (_eventLock)
        {
            if (limit < 1) limit = 100;
            if (limit > MaxEvents) limit = MaxEvents;
            var page = _events.Where(e => e.Seq > after)
                .Take(limit).Select(e => (object)e.ToDto()).ToList();
            return (page, _eventSeq);
        }
    }

    public long LastEventSeq
    {
        get { lock (_eventLock) return _eventSeq; }
    }

    // ── 多任务公平调度 ────────────────────────────────────────────────

    /// <summary>
    /// 全局连接预算：显式 GlobalConcurrency 时 = 档位 × 同时任务数
    /// （单任务永远能拿满档位，与 DownloadScheduler 同口径）；
    /// 自动时 = max(512, 机器推导 × 同时任务数) 封顶 8192 ——
    /// 自动预算只防整机连接爆炸，不许把单任务压到网盘配额以下。
    /// </summary>
    internal static int GlobalConnBudget(GeZiSettings s)
    {
        int planned = Math.Clamp(s.MaxConcurrentTasks, 1, 16);
        if (s.GlobalConcurrency > 0)
            return ConcurrencyBudget.ForExplicit(s.GlobalConcurrency, planned);
        int auto = ConcurrencyBudget.GlobalFor(
            ConcurrencyBudget.AvailableMemoryBytes(), ConcurrencyBudget.CpuCount(), 0);
        long budget = Math.Max(512L, (long)auto * planned);
        return budget > 8192 ? 8192 : (int)budget;
    }

    /// <summary>
    /// 连接配额再平衡：在跑任务（已占槽、未暂停）按
    /// FairConnAllocator 两级均分（单网盘预算 → 全局预算），
    /// 结果下发到各任务引擎的 LiveParallelCap 动态生效。
    /// 任务启停/暂停/恢复/取消/设置变更时调用；幂等、无在跑任务时
    /// 只清零已结束任务的展示配额。
    /// </summary>
    public void RebalanceConnections()
    {
        try
        {
            var settings = Settings;
            var running = _jobs.Values
                .Where(j => j.Started && !j.PauseRequested
                    && j.Status == "downloading" && j.Config != null)
                .OrderBy(j => j.CreatedAt).ToList();

            var runningIds = new HashSet<string>(running.Select(j => j.Id));
            foreach (var job in _jobs.Values)
                if (!runningIds.Contains(job.Id))
                    job.AllocatedChunks = 0;

            if (running.Count == 0)
                return;

            var wants = running
                .Select(j => j.ChunkCount > 0 ? j.ChunkCount : 16).ToList();
            var pans = running.Select(j =>
                Enum.TryParse<PanKind>(j.PanKind, true, out var k) ? (int)k : 0).ToList();
            var panBudgets = new Dictionary<int, int>
            {
                [(int)PanKind.Quark] = settings.QuarkConcurrency,
                [(int)PanKind.Uc] = settings.UcConcurrency,
                [(int)PanKind.Aliyun] = settings.AliyunConcurrency,
                [(int)PanKind.Xunlei] = settings.XunleiConcurrency,
                [(int)PanKind.C139] = settings.C139Concurrency,
                [(int)PanKind.Pan115] = settings.Pan115Concurrency,
                [(int)PanKind.Tianyi] = settings.TianyiConcurrency,
                [(int)PanKind.PikPak] = settings.PikPakConcurrency,
            };
            int[] alloc = FairConnAllocator.Allocate(
                wants, pans, panBudgets, GlobalConnBudget(settings));
            for (int i = 0; i < running.Count; i++)
            {
                running[i].AllocatedChunks = alloc[i];
                if (running[i].Config != null)
                    running[i].Config.LiveParallelCap = alloc[i];
            }
            WebLog.Instance.Debug("schedule",
                $"连接配额再平衡 running={running.Count} "
                + $"alloc=[{string.Join(",", alloc)}] "
                + $"want=[{string.Join(",", wants)}]");
        }
        catch (Exception ex)
        {
            // 调度失败绝不拖垮下载：配额保持旧值，任务照常跑
            WebLog.Instance.Warn("schedule", "连接配额再平衡失败：" + ex.Message);
        }
    }

    /// <summary>当前总速度（在跑任务滑动窗口之和，字节/秒）与已分配连接数。</summary>
    public (double totalSpeedBps, int allocatedConnections) ScheduleSnapshot()
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        double speed = 0;
        int alloc = 0;
        foreach (var job in _jobs.Values)
        {
            if (job.Status != "downloading") continue;
            speed += job.SpeedWin.BpsAt(nowMs);
            alloc += job.AllocatedChunks;
        }
        return (speed, alloc);
    }

    // ── 完成审计：大小校验 + .geziresume 清理确认 ─────────────────────

    /// <summary>
    /// 完成审计（纯文件判据，可自检）：目标文件必须存在且大小与期望
    /// 一致（期望 &lt;=0 时只查存在）；大小对了才确认清理
    /// .geziresume 残留（引擎正常完成时已删，这里兜底确认，
    /// 删不掉不判失败但如实报告）。大小不对时**保留**续传文件，
    /// 用户重试可接着补缺失段。
    /// </summary>
    internal static (bool ok, string message, bool resumeCleaned) AuditCompletedFile(
        string fullPath, long expectedSize)
    {
        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath))
            return (false, "下载完成但目标文件不存在，请重新下载", false);
        long actual;
        try { actual = new FileInfo(fullPath).Length; }
        catch (Exception ex)
        {
            return (false, "无法核对目标文件大小：" + ex.Message, false);
        }
        if (expectedSize > 0 && actual != expectedSize)
            return (false,
                $"文件大小校验失败（期望 {expectedSize} 字节，实际 {actual} 字节），"
                + "已保留断点，点重试可补齐缺失部分", false);

        string resumePath = fullPath + ".geziresume";
        bool cleaned = true;
        if (File.Exists(resumePath))
        {
            try { File.Delete(resumePath); }
            catch { cleaned = false; }
            if (File.Exists(resumePath))
                cleaned = false;
        }
        string msg = expectedSize > 0
            ? $"大小校验通过（{actual} 字节）"
            : "文件已落盘（源大小未知，未做大小比对）";
        if (!cleaned)
            msg += "；断点文件残留未能清理（不影响文件本身）";
        return (true, msg, cleaned);
    }

    /// <summary>
    /// 引擎报完成后、任务收尾前的审计：大小不符把任务改判 error
    /// （不许假完成）；通过则写 VerifyState（hash 模式且有期望哈希
    /// 记 "hash"，否则 "size"）。
    /// </summary>
    internal void AuditCompletedJob(DownloadJob job)
    {
        if (job == null || job.Status != "completed")
            return;
        string fullPath = "";
        try
        {
            fullPath = Path.Combine(ResolveDownloadPath(job.DestDir), job.Name);
        }
        catch { /* 路径不可用时 fullPath 为空，审计判不存在并给出明确错误 */ }

        var (ok, message, _) = AuditCompletedFile(fullPath, job.Size);
        if (!ok)
        {
            job.Status = "error";
            job.Error = message;
            job.VerifyState = "failed";
            job.VerifyMessage = message;
            job.Percent = job.Size > 0
                ? Math.Clamp(job.Downloaded * 100.0 / job.Size, 0, 100) : 0;
            WebLog.Instance.Warn("download",
                $"任务完成审计失败 id={job.Id} {message}");
            PersistJob(job, force: true);
            return;
        }
        bool hashMode = Settings.VerifyHashOnComplete
            && (!string.IsNullOrEmpty(job.FileSha256)
                || !string.IsNullOrEmpty(job.FileMd5));
        job.VerifyState = hashMode ? "hash" : "size";
        job.VerifyMessage = hashMode
            ? message + "；哈希校验通过（"
                + (!string.IsNullOrEmpty(job.FileSha256) ? "SHA256" : "MD5") + "）"
            : message;
        PersistJob(job, force: true);
    }

    // ── 任务列表过滤 / 批量操作 ───────────────────────────────────────

    /// <summary>
    /// 任务列表（keyword 匹配文件名包含、status 逗号分隔多状态，
    /// 均大小写不敏感；空 = 不过滤）。无参时与旧 ListJobs 等价。
    /// </summary>
    public List<object> ListJobs(string keyword, string status)
    {
        string kw = (keyword ?? "").Trim();
        var statuses = new HashSet<string>(
            (status ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);
        return _jobs.Values
            .Where(j => kw.Length == 0
                || (j.Name ?? "").IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
            .Where(j => statuses.Count == 0 || statuses.Contains(j.Status))
            .OrderByDescending(j => j.CreatedAt)
            .Select(j => (object)j.ToDto()).ToList();
    }

    /// <summary>批量操作单条结果。</summary>
    public sealed class BatchItemResult
    {
        public string Id = "";
        public bool Ok;
        public string Error = "";
        public object ToDto() => new { id = Id, ok = Ok, error = Error };
    }

    /// <summary>
    /// 批量暂停/继续/删除/重试。逐条执行、逐条报告，单条失败不拖垮
    /// 整批。action: pause / resume / delete / retry
    /// （retry 与 resume 同走 ResumeJobAsync，语义是失败/取消任务重跑）。
    /// </summary>
    public async Task<List<BatchItemResult>> BatchOperateAsync(
        string action, List<string> ids)
    {
        string act = (action ?? "").Trim().ToLowerInvariant();
        if (act is not ("pause" or "resume" or "delete" or "retry"))
            throw new ArgumentException(
                "批量操作只能是 pause / resume / delete / retry");
        var results = new List<BatchItemResult>();
        if (ids == null)
            return results;
        foreach (string id in ids.Distinct())
        {
            var r = new BatchItemResult { Id = id ?? "" };
            try
            {
                var job = GetJob(id);
                if (job == null)
                {
                    r.Error = "任务不存在";
                }
                else if (act == "pause")
                {
                    // 已暂停在批量语义下算未执行（单任务 Pause 保持旧行为）
                    r.Ok = job.Status != "paused" && Pause(id);
                    if (!r.Ok)
                        r.Error = job.Status switch
                        {
                            "completed" => "任务已完成，无需暂停",
                            "paused" => "任务已暂停",
                            "pending" => "任务待续传，尚未开始",
                            _ => "当前状态不可暂停",
                        };
                }
                else if (act == "delete")
                {
                    r.Ok = DeleteJob(id);
                    if (!r.Ok)
                        r.Error = "正在下载/排队中，请先暂停或取消再删除";
                }
                else // resume / retry
                {
                    var (ok, error) = await ResumeJobAsync(id).ConfigureAwait(false);
                    r.Ok = ok;
                    r.Error = error ?? "";
                }
            }
            catch (Exception ex)
            {
                r.Ok = false;
                r.Error = ApiErrorText.Friendly(ex);
            }
            results.Add(r);
        }
        WebLog.Instance.Info("download",
            $"批量操作 action={act} total={results.Count} "
            + $"ok={results.Count(r => r.Ok)} fail={results.Count(r => !r.Ok)}");
        RebalanceConnections();
        return results;
    }

    /// <summary>重试全部失败（error）任务，逐条报告。</summary>
    public async Task<List<BatchItemResult>> RetryAllFailedAsync()
    {
        var ids = _jobs.Values.Where(j => j.Status == "error")
            .OrderBy(j => j.CreatedAt).Select(j => j.Id).ToList();
        return await BatchOperateAsync("retry", ids).ConfigureAwait(false);
    }

    // ── 备份导入后重载 ────────────────────────────────────────────────

    /// <summary>
    /// 把状态里新增的持久化任务并入内存任务表（备份导入后调用）。
    /// 已在内存的 id 一律跳过（不打扰在跑任务）；新任务按重启恢复
    /// 状态机落位（downloading/queued → pending 待续传）。
    /// 返回新并入条数。
    /// </summary>
    public int ReloadJobsFromState()
    {
        if (_state == null) return 0;
        int added = 0;
        foreach (var pj in _state.ListJobs())
        {
            if (string.IsNullOrEmpty(pj.Id) || _jobs.ContainsKey(pj.Id))
                continue;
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
                Cts = new System.Threading.CancellationTokenSource(),
            };
            if (status is "pending" or "paused")
                job.Phase = status == "pending" ? "已导入，等待续传" : "已暂停 · 可继续";
            if (_jobs.TryAdd(job.Id, job))
                added++;
        }
        return added;
    }
}
