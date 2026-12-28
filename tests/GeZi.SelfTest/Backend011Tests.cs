// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 0.0.11 后端线离线自测：多任务公平调度 / 速度 ETA 平滑 / 完成审计 /
// 批量 API 逻辑 / 完成事件 / 备份加密包 / 小文件续传余量。
// 全部离线：假账号、临时目录，不发真实请求。

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Resume;
using GeZi.Providers;
using GeZi.Web;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static void TestFairConnAllocator()
        {
            var pan512 = new Dictionary<int, int> { [0] = 512, [3] = 16 };

            // 3 个夸克任务各要 256、网盘预算 512：均分且用满，差距 <=1，不饿死
            var a = FairConnAllocator.Allocate(
                new[] { 256, 256, 256 }, new[] { 0, 0, 0 }, pan512, 8192);
            Check("fair.equal_split",
                a.Sum() == 512 && a.Max() - a.Min() <= 1 && a.Min() >= 170,
                string.Join(",", a));

            // 小文件只要 4 路：省下的份额让给大文件，不闲置
            var b = FairConnAllocator.Allocate(
                new[] { 4, 256, 256 }, new[] { 0, 0, 0 }, pan512, 8192);
            Check("fair.small_want_redistributes",
                b[0] == 4 && b[1] == 254 && b[2] == 254,
                string.Join(",", b));

            // 网盘隔离：迅雷 16 路不侵占夸克 512，夸克也不挤迅雷
            var c = FairConnAllocator.Allocate(
                new[] { 256, 256, 16 }, new[] { 0, 0, 3 }, pan512, 8192);
            Check("fair.pan_isolation",
                c[0] == 256 && c[1] == 256 && c[2] == 16,
                string.Join(",", c));

            // 全局预算封顶：四家各要 256、全局 512 → 人人 128
            var big = new Dictionary<int, int>
                { [0] = 4096, [1] = 4096, [2] = 4096, [3] = 4096 };
            var d = FairConnAllocator.Allocate(
                new[] { 256, 256, 256, 256 }, new[] { 0, 1, 2, 3 }, big, 512);
            Check("fair.global_cap",
                d.Sum() == 512 && d.All(x => x == 128),
                string.Join(",", d));

            // 单任务拿满期望；期望 0 按 1 保底
            var e = FairConnAllocator.Allocate(
                new[] { 512 }, new[] { 0 }, pan512, 8192);
            Check("fair.single_full", e[0] == 512, string.Join(",", e));
            var f = FairConnAllocator.Allocate(
                new[] { 0, 100 }, new[] { 0, 0 }, pan512, 8192);
            Check("fair.want_floor_one", f[0] == 1 && f[1] == 100,
                string.Join(",", f));

            // 预算比任务数还小：人人保底 1 路能推进（宁可略超预算）
            var g = FairConnAllocator.Allocate(
                new[] { 100, 100, 100, 100 }, new[] { 0, 0, 0, 0 },
                new Dictionary<int, int> { [0] = 2 }, 2);
            Check("fair.floor_when_budget_tiny", g.All(x => x == 1),
                string.Join(",", g));

            // 空输入安全
            Check("fair.empty",
                FairConnAllocator.Allocate(
                    new int[0], new int[0], pan512, 512).Length == 0);
        }

        private static void TestSpeedWindow()
        {
            var w = new SpeedWindow();
            w.Sample(0, 0);
            w.Sample(1024 * 1024, 1000);
            w.Sample(2 * 1024 * 1024, 2000);
            double bps = w.BpsAt(2000);
            Check("speedwin.steady", Math.Abs(bps - 1024 * 1024) < 1,
                bps.ToString("0"));

            // ETA：还剩 10MB、1MB/s → 10 秒
            Check("speedwin.eta", w.EtaSeconds(2 * 1024 * 1024, 12 * 1024 * 1024, 2000) == 10);

            // 停滞衰减：2 秒后没新字节，速度应明显低于 1MB/s 且不为负
            double stalled = w.BpsAt(4000);
            Check("speedwin.stall_decays",
                stalled > 0 && stalled < 1024 * 1024, stalled.ToString("0"));
            // 长时间停滞归零
            Check("speedwin.stall_zero", w.BpsAt(20000) == 0);

            // 续传字节回退：窗口重置，不算负速度
            w.Sample(512 * 1024, 21000);
            Check("speedwin.rollback_resets", w.BpsAt(21000) == 0);

            // 速度太低 ETA 未知（-1），下完 ETA 0，总长未知 -1
            var slow = new SpeedWindow();
            slow.Sample(0, 0);
            slow.Sample(100, 2000);
            Check("speedwin.eta_unknown_slow",
                slow.EtaSeconds(100, 100 * 1024 * 1024, 2000) == -1);
            Check("speedwin.eta_done", slow.EtaSeconds(100, 100, 2000) == 0);
            Check("speedwin.eta_unknown_size", slow.EtaSeconds(100, 0, 2000) == -1);
        }

        private static void TestResumeMarginSmallFile()
        {
            const long mb = 1024L * 1024;
            // 8MB 单片下了 7MB：余量封顶为已下 1/8=896KB，不再整批 16MB 全退
            long margin = ResumeGuard.MarginForChunk(16 * mb, 1, 7 * mb);
            Check("resume_small.margin_capped", margin == 896L * 1024,
                margin.ToString());
            long pos = ResumeGuard.ResumedPosition(7 * mb, 8 * mb, margin);
            Check("resume_small.only_missing_tail",
                pos == 7 * mb - 896L * 1024 && pos > 0 && 8 * mb - pos < 2 * mb,
                pos.ToString());

            // 大文件半片进度远大于批：余量与原判据一致（整批 16MB）
            Check("resume_small.big_unchanged",
                ResumeGuard.MarginForChunk(16 * mb, 1, 500 * mb) == 16 * mb);

            // 多半片摊薄后仍受 1/8 封顶
            long m100 = ResumeGuard.MarginForChunk(16 * mb, 100, 1 * mb);
            Check("resume_small.shared_and_capped", m100 == 128L * 1024,
                m100.ToString());

            // 已下满的片不退余量；零进度保持零；对齐 4KB
            Check("resume_small.full_chunk_kept",
                ResumeGuard.ResumedPosition(8 * mb, 8 * mb, 16 * mb) == 8 * mb);
            Check("resume_small.zero_kept",
                ResumeGuard.ResumedPosition(0, 8 * mb, 16 * mb) == 0);
            long aligned = ResumeGuard.ResumedPosition(100 * 1024, mb, 64 * 1024);
            Check("resume_small.aligned_and_positive",
                aligned == 36L * 1024 && aligned % 4096 == 0,
                aligned.ToString());
        }

        private static void TestCompletionAudit()
        {
            string dir = Path.Combine(_tmp, "audit");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "movie.mkv");
            File.WriteAllBytes(file, new byte[12345]);
            File.WriteAllText(file + ".geziresume", "GZRESUME fake");

            // 大小对 + 残留断点文件：通过且清理确认
            var ok = DownloadManager.AuditCompletedFile(file, 12345);
            Check("audit.size_ok_resume_cleaned",
                ok.ok && ok.resumeCleaned && !File.Exists(file + ".geziresume"),
                ok.message);

            // 大小不对：判失败且保留断点供重试补齐
            File.WriteAllText(file + ".geziresume", "GZRESUME fake");
            var bad = DownloadManager.AuditCompletedFile(file, 99999);
            Check("audit.size_mismatch_keeps_resume",
                !bad.ok && File.Exists(file + ".geziresume"), bad.message);

            // 文件不存在：判失败（不许假完成）
            var missing = DownloadManager.AuditCompletedFile(
                Path.Combine(dir, "nope.bin"), 10);
            Check("audit.missing_fails", !missing.ok);

            // 期望大小未知：只查存在
            var unknown = DownloadManager.AuditCompletedFile(file, 0);
            Check("audit.unknown_size_exists_ok", unknown.ok, unknown.message);
        }

        private static DownloadManager MakeManagerWithJobs(
            string tag, out GeZiState state, out string root)
        {
            root = Path.Combine(_tmp, tag + "-root");
            Directory.CreateDirectory(root);
            Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", root);
            state = new GeZiState(Path.Combine(_tmp, tag + "-state"));
            return new DownloadManager(state);
        }

        private static void SeedJob(GeZiState state, string id, string name,
            string status, long createdAt)
        {
            state.UpsertJob(new PersistedJob
            {
                Id = id,
                Name = name,
                PanKind = "Quark",
                AccountId = "missing-account",
                DestDir = "",
                Size = 1024 * 1024,
                Downloaded = 0,
                Status = status,
                CreatedAt = createdAt,
                SourceKind = "share",
                ShareId = "share-x",
                FileFid = "fid-x",
            });
        }

        private static void TestBatchOpsAndEvents()
        {
            string oldRoot = Environment.GetEnvironmentVariable("GEZI_DOWNLOAD_ROOT");
            try
            {
                var mgr = MakeManagerWithJobs("batch", out var state, out _);
                // 先种子再重建 manager 才能走 RestoreJobs；上面 mgr 为空表，
                // 种子后用 ReloadJobsFromState 并入（同时覆盖导入重载路径）
                SeedJob(state, "j-error", "Alpha.mkv", "error", 1000);
                SeedJob(state, "j-done", "beta.mp4", "completed", 2000);
                SeedJob(state, "j-pending", "Gamma.mkv", "downloading", 3000);
                SeedJob(state, "j-paused", "delta.bin", "paused", 4000);
                int added = mgr.ReloadJobsFromState();
                Check("batch.reload_added", added == 4, added.ToString());
                Check("batch.reload_idempotent", mgr.ReloadJobsFromState() == 0);
                Check("batch.pending_after_reload",
                    mgr.GetJob("j-pending").Status == "pending");

                // 过滤：keyword 大小写不敏感、status 多值
                Check("batch.filter_keyword",
                    mgr.ListJobs("alpha", "").Count == 1);
                Check("batch.filter_status_multi",
                    mgr.ListJobs("", "error,completed").Count == 2);
                Check("batch.filter_none", mgr.ListJobs("", "").Count == 4);
                Check("batch.filter_miss",
                    mgr.ListJobs("zzz", "").Count == 0);

                // 批量删除：已完成可删、不存在逐条报错不拖垮整批
                var del = mgr.BatchOperateAsync("delete",
                    new List<string> { "j-done", "j-missing" })
                    .GetAwaiter().GetResult();
                Check("batch.delete_partial",
                    del.Count == 2 && del[0].Ok && !del[1].Ok
                    && del[1].Error.Length > 0);

                // 批量暂停：pending/paused 都不可暂停且给出原因
                var pause = mgr.BatchOperateAsync("pause",
                    new List<string> { "j-pending", "j-paused" })
                    .GetAwaiter().GetResult();
                Check("batch.pause_reasons",
                    pause.All(r => !r.Ok && r.Error.Length > 0),
                    string.Join(";", pause.Select(r => r.Error)));

                // 重试全部失败：账号已删 → 逐条失败原因，不发网络请求
                var retry = mgr.RetryAllFailedAsync().GetAwaiter().GetResult();
                Check("batch.retry_failed_reported",
                    retry.Count == 1 && !retry[0].Ok
                    && retry[0].Error.Contains("账号"),
                    retry.Count > 0 ? retry[0].Error : "empty");

                // 非法 action 抛中文参数错误
                bool threw = false;
                try
                {
                    mgr.BatchOperateAsync("explode", new List<string>())
                        .GetAwaiter().GetResult();
                }
                catch (ArgumentException) { threw = true; }
                Check("batch.bad_action", threw);

                // 完成事件：取消待续传任务产生 cancelled 事件，增量可拉
                Check("events.cancel_pending", mgr.Cancel("j-pending"));
                var (events, lastSeq) = mgr.ListEvents(0, 100);
                string eventsJson = JsonSerializer.Serialize(events);
                Check("events.recorded",
                    lastSeq >= 1 && eventsJson.Contains("j-pending")
                    && eventsJson.Contains("cancelled"), eventsJson);
                var (none, _) = mgr.ListEvents(lastSeq, 100);
                Check("events.incremental_empty", none.Count == 0);
                // 重复取消不产生重复事件
                mgr.Cancel("j-pending");
                Check("events.no_duplicate", mgr.LastEventSeq == lastSeq);
            }
            finally
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", oldRoot);
            }
        }

        private static void TestRebalanceConnections()
        {
            string oldRoot = Environment.GetEnvironmentVariable("GEZI_DOWNLOAD_ROOT");
            try
            {
                var mgr = MakeManagerWithJobs("rebalance", out var state, out _);
                SeedJob(state, "r1", "a.bin", "downloading", 1000);
                SeedJob(state, "r2", "b.bin", "downloading", 2000);
                SeedJob(state, "r3", "c.bin", "downloading", 3000);
                mgr.ReloadJobsFromState();
                foreach (string id in new[] { "r1", "r2", "r3" })
                {
                    var job = mgr.GetJob(id);
                    job.Started = true;
                    job.Status = "downloading";
                    job.ChunkCount = 256;
                    job.Config = new DownloadConfiguration();
                }
                // 3 任务各要 256、夸克预算 512：均分下发到引擎配额
                mgr.RebalanceConnections();
                int[] alloc = new[] { "r1", "r2", "r3" }
                    .Select(id => mgr.GetJob(id).AllocatedChunks).ToArray();
                Check("rebalance.fair_alloc",
                    alloc.Sum() == 512 && alloc.Max() - alloc.Min() <= 1,
                    string.Join(",", alloc));
                Check("rebalance.live_cap_applied",
                    new[] { "r1", "r2", "r3" }.All(id =>
                        mgr.GetJob(id).Config.LiveParallelCap
                        == mgr.GetJob(id).AllocatedChunks));

                // 一个暂停后配额还给其余两个（各拿满 256）
                var paused = mgr.GetJob("r3");
                paused.PauseRequested = true;
                paused.Status = "paused";
                mgr.RebalanceConnections();
                Check("rebalance.pause_releases",
                    mgr.GetJob("r1").AllocatedChunks == 256
                    && mgr.GetJob("r2").AllocatedChunks == 256
                    && mgr.GetJob("r3").AllocatedChunks == 0,
                    mgr.GetJob("r1").AllocatedChunks + ","
                    + mgr.GetJob("r2").AllocatedChunks);

                // 全局预算口径：显式档位×任务数；自动不低于 512
                Check("rebalance.global_explicit",
                    DownloadManager.GlobalConnBudget(new GeZiSettings
                    {
                        GlobalConcurrency = 512,
                        MaxConcurrentTasks = 3,
                    }) == 1536);
                Check("rebalance.global_auto_floor",
                    DownloadManager.GlobalConnBudget(new GeZiSettings()) >= 512);

                // LiveParallelCap 默认不限、负数归零
                var cfg = new DownloadConfiguration();
                Check("rebalance.live_cap_default_unlimited",
                    cfg.LiveParallelCap == 0);
                cfg.LiveParallelCap = -5;
                Check("rebalance.live_cap_negative_zero", cfg.LiveParallelCap == 0);
            }
            finally
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", oldRoot);
            }
        }

        private static void TestSettingsBackup()
        {
            string dirA = Path.Combine(_tmp, "backup-a");
            var stateA = new GeZiState(dirA);
            var rec = stateA.UpsertAccount(PanKind.Quark, "acc-1", "夸克主号",
                new PanCredential { QuarkCookie = "__pus=SECRET_MARKER_COOKIE" });
            var settings = stateA.GetSettings();
            settings.VerifyHashOnComplete = true;
            settings.MaxConcurrentTasks = 5;
            stateA.UpdateSettings(settings, "PROXY_SECRET_MARKER");
            var pj = new PersistedJob
            {
                Id = "job-1",
                Name = "film.mkv",
                PanKind = "Quark",
                AccountId = rec.Id,
                Status = "pending",
                ShareId = "share-1",
                FileFid = "fid-1",
                CreatedAt = 12345,
            };
            pj.SetPasscode("PASSCODE_MARKER");
            stateA.UpsertJob(pj);

            string envelope = SettingsBackup.Encrypt(
                stateA.BuildBackupPayload("0.0.11"), "correct horse battery");
            // 导出无明文凭据/口令
            Check("backup.no_plaintext",
                !envelope.Contains("SECRET_MARKER_COOKIE")
                && !envelope.Contains("PROXY_SECRET_MARKER")
                && !envelope.Contains("PASSCODE_MARKER")
                && !envelope.Contains("correct horse"));
            Check("backup.envelope_shape",
                envelope.Contains("GEZI-BACKUP")
                && envelope.Contains("PBKDF2-HMAC-SHA256"));

            // 短口令拒绝导出
            bool shortThrew = false;
            try { SettingsBackup.Encrypt("{}", "short"); }
            catch (ArgumentException) { shortThrew = true; }
            Check("backup.short_password_rejected", shortThrew);

            // 错口令 / 篡改密文 / 非备份文件 / 版本过新
            bool wrongThrew = false;
            try { SettingsBackup.Decrypt(envelope, "wrong password!!"); }
            catch (ArgumentException ex)
            {
                wrongThrew = ex.Message.Contains("口令不正确");
            }
            Check("backup.wrong_password", wrongThrew);

            string tampered = envelope.Replace(
                "\"cipher\": \"", "\"cipher\": \"A");
            bool tamperThrew = false;
            try { SettingsBackup.Decrypt(tampered, "correct horse battery"); }
            catch (ArgumentException) { tamperThrew = true; }
            Check("backup.tamper_detected", tamperThrew);

            bool magicThrew = false;
            try { SettingsBackup.Decrypt("{\"magic\":\"OTHER\"}", "whatever123"); }
            catch (ArgumentException) { magicThrew = true; }
            Check("backup.bad_magic", magicThrew);

            string future = envelope.Replace("\"version\": 1", "\"version\": 99");
            bool futureThrew = false;
            try { SettingsBackup.Decrypt(future, "correct horse battery"); }
            catch (ArgumentException ex)
            {
                futureThrew = ex.Message.Contains("升级");
            }
            Check("backup.future_version", futureThrew);

            // 导入到新状态：账号/任务/设置全恢复，凭据可用
            string payload = SettingsBackup.Decrypt(envelope, "correct horse battery");
            var stateB = new GeZiState(Path.Combine(_tmp, "backup-b"));
            var imported = stateB.ImportBackupPayload(payload, "overwrite", true);
            Check("backup.import_counts",
                imported.AccountsAdded == 1 && imported.JobsAdded == 1
                && imported.SettingsApplied,
                $"acc={imported.AccountsAdded} jobs={imported.JobsAdded}");
            Check("backup.import_credential",
                stateB.FindAccount("acc-1").ToCredential().QuarkCookie
                == "__pus=SECRET_MARKER_COOKIE");
            var importedSettings = stateB.GetSettings();
            Check("backup.import_settings",
                importedSettings.VerifyHashOnComplete
                && importedSettings.MaxConcurrentTasks == 5
                && GeZi.Core.Support.SecretProtector.UnprotectField(
                    importedSettings.ProxyPassword) == "PROXY_SECRET_MARKER");
            Check("backup.import_job_passcode_encrypted_at_rest",
                stateB.ListJobs()[0].PlainPasscode() == "PASSCODE_MARKER"
                && !File.ReadAllText(Path.Combine(_tmp, "backup-b", "gezi.state.json"))
                    .Contains("PASSCODE_MARKER"));

            // 本机改掉账号后：skip 保留本机、overwrite 恢复备份值；任务同 id 跳过
            stateB.UpsertAccount(PanKind.Quark, "acc-1", "本机改名",
                new PanCredential { QuarkCookie = "__pus=LOCAL" });
            var skipped = stateB.ImportBackupPayload(payload, "skip", false);
            Check("backup.import_skip_keeps_local",
                skipped.AccountsSkipped == 1 && skipped.JobsSkipped == 1
                && stateB.FindAccount("acc-1").ToCredential().QuarkCookie
                    == "__pus=LOCAL");
            var overwritten = stateB.ImportBackupPayload(payload, "overwrite", false);
            Check("backup.import_overwrite_restores",
                overwritten.AccountsOverwritten == 1
                && stateB.FindAccount("acc-1").ToCredential().QuarkCookie
                    == "__pus=SECRET_MARKER_COOKIE");
        }

        // 引擎级小文件续传回归：2MB 单片已下 1.5MB、写合并批默认 16MB，
        // 0.0.11 前安全余量(16MB)+首片归零 → 整份重下；
        // 现在只退已下 1/8 余量补尾段，服务端实际供字节远小于全量。
        private static void TestDlEngineSmallFileResume()
        {
            string dir = Path.Combine(_tmp, "dl-small-resume");
            Directory.CreateDirectory(dir);
            byte[] data = DlData(2 * 1024 * 1024, 41);
            string dest = Path.Combine(dir, "small.bin");
            var partial = new byte[data.Length];
            Array.Copy(data, partial, 1536 * 1024);
            File.WriteAllBytes(dest, partial);
            File.WriteAllText(dest + ".geziresume",
                "GZRESUME 1\n"
                + "total 2097152\n"
                + "chunk 0 2097151 1572864\n");

            using (var server = new DlTestServer(
                req => DlServeFile(req, data, "\"small\"")))
            {
                DlDownload(server.BaseUrl + "/file.bin", dest, DlCfg(4, 2));
                long served = server.ServedBytes;
                bool sawTailStart = server.Requests.Any(
                    r => r.HasRange && r.RangeStart > 1024 * 1024);
                Check("dl.resume.small_file_only_tail",
                    DlHashFile(dest) == DlHash(data)
                    && sawTailStart
                    && served < 1024 * 1024,
                    "served=" + served + " total=" + data.Length
                    + " ranges=" + string.Join(",", server.Requests.Select(
                        r => r.HasRange ? r.RangeStart + "-" + r.RangeEnd : "norange")));
                Check("dl.resume.small_file_resume_cleaned",
                    !File.Exists(dest + ".geziresume"));
            }
        }

        private static void TestVerifyHashSetting()
        {
            // 默认关（旧设置 JSON 无字段时同样为关）
            Check("verify_setting.default_off",
                !new GeZiSettings().VerifyHashOnComplete);
            string dtoJson = JsonSerializer.Serialize(new GeZiSettings().ToDto());
            Check("verify_setting.dto_exposed",
                dtoJson.Contains("verifyHashOnComplete"), dtoJson);
            var on = new GeZiSettings { VerifyHashOnComplete = true };
            Check("verify_setting.dto_on",
                JsonSerializer.Serialize(on.ToDto())
                    .Contains("\"verifyHashOnComplete\":true"));
        }
    }
}
