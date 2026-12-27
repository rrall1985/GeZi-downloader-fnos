// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// fnOS Web 版补齐项的离线自测：凭据续期回写 + 文件夹递归解析。
// 全部用假凭据与 mock 目录树，不发真实账号请求。

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers;
using GeZi.Providers.Shared;
using GeZi.Web;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static void TestCredentialMerge()
        {
            var cur = new PanCredential
            {
                QuarkCookie = "__pus=a; __puus=old",
                RefreshToken = "rt-old",
                AccessToken = "at-old",
                DeviceId = "dev-old",
            };
            // 空值不覆盖、相同值不算变化、新值合并并报告字段名
            var changed = cur.MergeNonEmptyFrom(new PanCredential
            {
                QuarkCookie = "",
                RefreshToken = "rt-new",
                AccessToken = "at-old",
                CaptchaToken = "cap-new",
                DeviceId = "",
            });
            Check("credmerge.changed_fields",
                changed.Count == 2 && changed.Contains("RefreshToken") && changed.Contains("CaptchaToken"),
                string.Join(",", changed));
            Check("credmerge.empty_keeps_old", cur.QuarkCookie == "__pus=a; __puus=old" && cur.DeviceId == "dev-old");
            Check("credmerge.new_applied", cur.RefreshToken == "rt-new" && cur.CaptchaToken == "cap-new");
            Check("credmerge.null_snapshot", cur.MergeNonEmptyFrom(null).Count == 0);
            Check("credmerge.no_change_no_fields",
                cur.MergeNonEmptyFrom(cur.Clone()).Count == 0);
        }

        private static void TestCredentialWriteback()
        {
            string dir = Path.Combine(_tmp, "state-writeback");
            var state = new GeZiState(dir);
            var rec = state.UpsertAccount(PanKind.Aliyun, null, "测试账号",
                new PanCredential { RefreshToken = "rt-1", AccessToken = "at-1" });

            // 模拟阿里 refresh_token 轮换后回写
            var changed = state.UpdateCredential(rec.Id, new PanCredential
            {
                RefreshToken = "rt-2",
                AccessToken = "at-2",
                AliyunDeviceId = "dev-1",
                AliyunDevicePrivateKey = "key-1",
            });
            Check("writeback.changed", changed.Count == 4, string.Join(",", changed));

            // 重新加载状态文件，确认落盘且加密（文件里不能有明文 token）
            string raw = File.ReadAllText(Path.Combine(dir, "gezi.state.json"));
            Check("writeback.encrypted_at_rest",
                !raw.Contains("rt-2") && !raw.Contains("at-2") && !raw.Contains("key-1"));
            var reloaded = new GeZiState(dir).FindAccount(rec.Id);
            var cred = reloaded.ToCredential();
            Check("writeback.persisted",
                cred.RefreshToken == "rt-2" && cred.AccessToken == "at-2"
                && cred.AliyunDeviceId == "dev-1" && cred.AliyunDevicePrivateKey == "key-1");

            // 无变化不写盘（防抖）：文件修改时间不变
            string path = Path.Combine(dir, "gezi.state.json");
            var mtime = File.GetLastWriteTimeUtc(path);
            Thread.Sleep(20);
            var none = state.UpdateCredential(rec.Id, new PanCredential { RefreshToken = "rt-2" });
            Check("writeback.no_change_no_save",
                none.Count == 0 && File.GetLastWriteTimeUtc(path) == mtime);

            // 空快照字段不清空已有凭据；未知账号安全返回
            state.UpdateCredential(rec.Id, new PanCredential());
            Check("writeback.empty_snapshot_keeps",
                new GeZiState(dir).FindAccount(rec.Id).ToCredential().RefreshToken == "rt-2");
            Check("writeback.unknown_account",
                state.UpdateCredential("no-such-id", new PanCredential { RefreshToken = "x" }).Count == 0);
        }

        private sealed class FakeTreeProvider : IPanProvider
        {
            // fid -> 子条目；特殊 fid "boom" 列举时抛错，"loop" 指回根目录的目录
            public Dictionary<string, List<PanFileEntry>> Tree =
                new Dictionary<string, List<PanFileEntry>>();

            public PanKind Kind => PanKind.Quark;
            public string DisplayName => "fake";
            public PanCapabilities Capabilities => new PanCapabilities();
            public bool IsLoggedIn => true;
            public string AccountName => "";
            public string AccountId => "";
            public string AvatarUrl => "";
            public string LastError => "";

            public Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
                PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
            {
                if (parentFid == "boom")
                    throw new InvalidOperationException("mock list failure");
                Tree.TryGetValue(parentFid ?? "0", out var list);
                return Task.FromResult<IReadOnlyList<PanFileEntry>>(
                    list ?? new List<PanFileEntry>());
            }

            public Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
                PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
                => Task.FromResult<IReadOnlyList<DownloadLink>>(new List<DownloadLink>());
            public Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
                IList<PanFileEntry> files, CancellationToken cancel = default)
                => Task.FromResult<IReadOnlyList<DownloadLink>>(new List<DownloadLink>());
            public Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
                => Task.CompletedTask;
            public Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
                => Task.CompletedTask;
            public Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
                => Task.FromResult((true, ""));
            public Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
                string parentId, CancellationToken cancel = default)
                => Task.FromResult<IReadOnlyList<QuarkFileEntry>>(new List<QuarkFileEntry>());
            public Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
                => Task.FromResult(new PanSpaceInfo());
            public Task<ShareProbeResult> ProbeShareAsync(
                PanShareRef shareRef, CancellationToken cancel = default)
                => Task.FromResult(new ShareProbeResult());
            public void Dispose() { }
        }

        private static PanFileEntry F(string fid, string name, bool dir = false)
            => new PanFileEntry { Fid = fid, Name = name, IsDir = dir, Size = dir ? 0 : 100 };

        private static void TestShareTreeExpander()
        {
            var fake = new FakeTreeProvider();
            fake.Tree["0"] = new List<PanFileEntry>
            {
                F("d1", "电影", true), F("f1", "说明.txt"), F("boom", "坏目录", true),
            };
            fake.Tree["d1"] = new List<PanFileEntry>
            {
                F("d2", "2026", true), F("f2", "a.mkv"), F("f2", "a-副本.mkv"), // 重复 fid
            };
            fake.Tree["d2"] = new List<PanFileEntry>
            {
                F("f3", "b.mkv"), F("d1", "回环", true), // 目录 fid 回环
            };
            var share = new PanShareRef { Kind = PanKind.Quark, ShareId = "s1" };

            var result = ShareTreeExpander.ExpandAsync(fake, share, "0")
                .GetAwaiter().GetResult();
            var paths = result.Entries.Select(e => e.RelativePath).ToList();
            Check("tree.preorder_paths",
                paths.SequenceEqual(new[]
                {
                    "电影", "电影/2026", "电影/2026/b.mkv", "电影/a.mkv",
                    "说明.txt", "坏目录",
                }),
                string.Join(" | ", paths));
            Check("tree.depths",
                result.Entries.First(e => e.RelativePath == "电影/2026/b.mkv").Depth == 2);
            Check("tree.entry_relative_path_set",
                result.Entries.All(e => e.Entry.RelativePath == e.RelativePath));
            Check("tree.duplicates_skipped", result.DuplicatesSkipped == 2,
                result.DuplicatesSkipped.ToString());
            Check("tree.single_dir_error_reported",
                result.Errors.Count == 1 && result.Errors[0].RelativePath == "坏目录");
            Check("tree.not_truncated", !result.Truncated);

            // 上限截断
            var capped = ShareTreeExpander.ExpandAsync(fake, share, "0",
                new ShareTreeOptions { MaxEntries = 3 }).GetAwaiter().GetResult();
            Check("tree.max_entries_truncates",
                capped.Truncated && capped.Entries.Count == 3,
                capped.Entries.Count + " " + capped.TruncateReason);

            var shallow = ShareTreeExpander.ExpandAsync(fake, share, "0",
                new ShareTreeOptions { MaxDepth = 0 }).GetAwaiter().GetResult();
            Check("tree.max_depth_truncates",
                shallow.Truncated && shallow.Entries.All(e => e.Depth == 0));

            // 根目录失败直接抛（分享不可用）
            bool threw = false;
            try
            {
                ShareTreeExpander.ExpandAsync(fake, share, "boom")
                    .GetAwaiter().GetResult();
            }
            catch (InvalidOperationException) { threw = true; }
            Check("tree.root_failure_throws", threw);
        }

        private static void TestRelativeDirOf()
        {
            Check("reldir.nested", DownloadManager.RelativeDirOf("电影/2026/b.mkv") == "电影/2026");
            Check("reldir.root_file", DownloadManager.RelativeDirOf("说明.txt") == "");
            Check("reldir.traversal_dropped",
                DownloadManager.RelativeDirOf("../../etc/passwd") == "etc");
            Check("reldir.backslash", DownloadManager.RelativeDirOf("a\\b\\c.txt") == "a/b");
            Check("reldir.illegal_chars",
                !DownloadManager.RelativeDirOf("a:b/c?.txt").Contains(":"));
            Check("reldir.empty", DownloadManager.RelativeDirOf("") == ""
                && DownloadManager.RelativeDirOf(null) == "");
        }
        private static void TestJobPersistence()
        {
            // 重启恢复状态机
            Check("job.restart_downloading_pending",
                PersistedJob.StatusAfterRestart("downloading") == "pending");
            Check("job.restart_queued_pending",
                PersistedJob.StatusAfterRestart("queued") == "pending");
            Check("job.restart_paused_kept",
                PersistedJob.StatusAfterRestart("paused") == "paused");
            Check("job.restart_terminal_kept",
                PersistedJob.StatusAfterRestart("completed") == "completed"
                && PersistedJob.StatusAfterRestart("error") == "error"
                && PersistedJob.StatusAfterRestart("cancelled") == "cancelled");

            string dir = Path.Combine(_tmp, "state-jobs");
            var state = new GeZiState(dir);
            var job = new PersistedJob
            {
                Id = "job1", Name = "a.mkv", PanKind = "Quark",
                AccountId = "acc1", DestDir = "电影", RelativePath = "电影/a.mkv",
                Size = 1000, Downloaded = 400, Percent = 40,
                Status = "downloading", CreatedAt = 1000,
                ShareId = "share1", ShareStartFid = "0", FileFid = "fid1",
                StoredIds = new List<string> { "stored1" },
            };
            job.SetPasscode("code-1234");
            job.SetFileToken("token-5678");
            state.UpsertJob(job);

            string raw = File.ReadAllText(Path.Combine(dir, "gezi.state.json"));
            Check("job.secrets_encrypted_at_rest",
                !raw.Contains("code-1234") && !raw.Contains("token-5678"));

            var loaded = new GeZiState(dir).ListJobs();
            Check("job.persisted_roundtrip",
                loaded.Count == 1 && loaded[0].Name == "a.mkv"
                && loaded[0].Downloaded == 400
                && loaded[0].PlainPasscode() == "code-1234"
                && loaded[0].PlainFileToken() == "token-5678"
                && loaded[0].StoredIds.Contains("stored1"));

            // 更新同一任务不重复、状态可推进到终态
            job.Status = "completed"; job.Downloaded = 1000; job.Percent = 100;
            state.UpsertJob(job);
            var after = new GeZiState(dir).ListJobs();
            Check("job.upsert_no_duplicate",
                after.Count == 1 && after[0].Status == "completed");

            // 清空历史只删终态，未完成保留
            state.UpsertJob(new PersistedJob
            {
                Id = "job2", Name = "b.mkv", Status = "pending", CreatedAt = 2000,
            });
            int cleared = state.ClearFinishedJobs();
            var rest = new GeZiState(dir).ListJobs();
            Check("job.clear_finished_keeps_pending",
                cleared == 1 && rest.Count == 1 && rest[0].Id == "job2");

            Check("job.delete", state.DeleteJob("job2")
                && new GeZiState(dir).ListJobs().Count == 0);
        }

        private static void TestSettings()
        {
            string dir = Path.Combine(_tmp, "state-settings");
            var state = new GeZiState(dir);
            var def = state.GetSettings();
            Check("settings.defaults",
                def.ProxyMode == "none" && !def.AutoResume
                && def.MaxConcurrentTasks == 3 && def.XunleiConcurrency == 16);

            var input = def.Clone();
            input.DownloadSubdir = "电影/2026";
            input.MaxBytesPerSecond = 10 * 1024 * 1024;
            input.MaxConcurrentTasks = 99; // 应夹到 16
            input.ProxyMode = "socks5";
            input.ProxyHost = "127.0.0.1";
            input.ProxyPort = 1080;
            input.ProxyUsername = "user1";
            input.AutoResume = true;
            var saved = state.UpdateSettings(input, "proxy-pass-1");
            Check("settings.clamped", saved.MaxConcurrentTasks == 16);
            string raw = File.ReadAllText(Path.Combine(dir, "gezi.state.json"));
            Check("settings.proxy_password_encrypted", !raw.Contains("proxy-pass-1"));
            Check("settings.dto_no_password",
                !saved.ToDto().ToString().Contains("proxy-pass-1"));

            // 密码 null 保持、空串清除
            var keep = state.UpdateSettings(state.GetSettings(), null);
            Check("settings.password_kept",
                GeZi.Core.Support.SecretProtector.UnprotectField(keep.ProxyPassword)
                    == "proxy-pass-1");
            var clearedPw = state.UpdateSettings(state.GetSettings(), "");
            Check("settings.password_cleared",
                string.IsNullOrEmpty(
                    GeZi.Core.Support.SecretProtector.UnprotectField(clearedPw.ProxyPassword)));

            // 校验：路径穿越与坏代理被拒且不落盘
            bool threw = false;
            try
            {
                var bad = state.GetSettings();
                bad.DownloadSubdir = "../etc";
                state.UpdateSettings(bad, null);
            }
            catch (ArgumentException) { threw = true; }
            Check("settings.traversal_rejected", threw
                && new GeZiState(dir).GetSettings().DownloadSubdir == "电影/2026");

            threw = false;
            try
            {
                var bad = state.GetSettings();
                bad.ProxyMode = "http"; bad.ProxyHost = ""; bad.ProxyPort = 0;
                state.UpdateSettings(bad, null);
            }
            catch (ArgumentException) { threw = true; }
            Check("settings.bad_proxy_rejected", threw);

            // 代理注入配置层：显式代理优先、none 直连
            GeZi.Core.Support.NetworkOptions.ConfigureProxy(
                "socks5", "127.0.0.1", 1080, "user1", "proxy-pass-1");
            using (var handler = new System.Net.Http.HttpClientHandler())
            {
                GeZi.Core.Support.NetworkOptions.ApplyTo(handler);
                Check("settings.proxy_injected_handler",
                    handler.UseProxy && handler.Proxy != null
                    && handler.Proxy.GetProxy(new Uri("https://example.com"))
                        .Scheme == "socks5");
            }
            GeZi.Core.Support.NetworkOptions.ConfigureProxy("none", "", 0, "", "");
            using (var handler = new System.Net.Http.HttpClientHandler())
            {
                GeZi.Core.Support.NetworkOptions.ApplyTo(handler);
                Check("settings.proxy_none_direct", !handler.UseProxy);
            }
        }

    }
}
