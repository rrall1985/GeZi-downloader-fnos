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
using System.Text.Json;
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

            // 自有目录 mock：fid -> 子条目；"boom" 列举时抛错
            public Dictionary<string, List<QuarkFileEntry>> OwnTree =
                new Dictionary<string, List<QuarkFileEntry>>();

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
            {
                if (parentId == "boom")
                    throw new InvalidOperationException("mock own list failure");
                OwnTree.TryGetValue(parentId ?? "0", out var list);
                return Task.FromResult<IReadOnlyList<QuarkFileEntry>>(
                    list ?? new List<QuarkFileEntry>());
            }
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


        // ── 批量导入拆分 ──────────────────────────────────────────────
        private static void TestShareTextSplitter()
        {
            string text =
                "【电影合集】链接：https://pan.quark.cn/s/abc123XYZ 提取码：qwer\n"
                + "备用 drive.uc.cn/s/ucShare88 访问码：asdf 这是说明文字\n"
                + "阿里 https://www.alipan.com/s/aliShare77?pwd=1357\n"
                + "迅雷 pan.xunlei.com/s/xlShare66 密码：zxcv\n"
                + "重复 https://pan.quark.cn/s/abc123XYZ 提取码：qwer\n"
                + "子目录 https://pan.quark.cn/s/abc123XYZ/0123456789abcdef0123456789abcdef";
            var refs = ShareTextSplitter.Split(text);
            Check("split.mixed_count_dedup", refs.Count == 5,
                refs.Count + " " + string.Join(",", refs.Select(r => r.Kind + ":" + r.ShareId)));
            Check("split.kinds_order",
                refs.Select(r => r.Kind).SequenceEqual(new[]
                {
                    PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei, PanKind.Quark,
                }));
            Check("split.passcode_associated",
                refs[0].Passcode == "qwer" && refs[1].Passcode == "asdf"
                && refs[2].Passcode == "1357" && refs[3].Passcode == "zxcv",
                string.Join(",", refs.Select(r => r.Passcode)));
            Check("split.subfolder_kept",
                refs[4].StartFid == "0123456789abcdef0123456789abcdef"
                && refs[4].Passcode == "");

            // 裸域名四家
            var bare = ShareTextSplitter.Split(
                "pan.quark.cn/s/bareQuark1 aliyundrive.com/s/bareAli22 "
                + "drive.uc.cn/s/bareUc333 pan.xunlei.com/s/bareXl444");
            Check("split.bare_domains", bare.Count == 4
                && bare.Select(r => r.Kind).SequenceEqual(new[]
                {
                    PanKind.Quark, PanKind.Aliyun, PanKind.Uc, PanKind.Xunlei,
                }),
                bare.Count.ToString());

            // 提取码不串到上一条
            var noCross = ShareTextSplitter.Split(
                "https://pan.quark.cn/s/aaa11111\n"
                + "https://pan.quark.cn/s/bbb22222 提取码：only2");
            Check("split.passcode_no_cross",
                noCross.Count == 2 && noCross[0].Passcode == ""
                && noCross[1].Passcode == "only2");

            // 上限 20
            string many = string.Join("\n", Enumerable.Range(0, 25)
                .Select(i => "https://pan.quark.cn/s/share" + i.ToString("D4")));
            Check("split.limit_20", ShareTextSplitter.Split(many).Count == 20);

            // 无链接 / 伪装域名
            Check("split.none", ShareTextSplitter.Split("只有说明文字，没有链接").Count == 0
                && ShareTextSplitter.Split("").Count == 0
                && ShareTextSplitter.Split(null).Count == 0);
            Check("split.spoof_rejected",
                ShareTextSplitter.Split("https://quark.cn.evil.com/s/xxxx1234").Count == 0
                && ShareTextSplitter.Split("evilquark.cn/s/xxxx1234").Count == 0);
        }

        // ── 直链导出 ──────────────────────────────────────────────────
        private static void TestLinkExportText()
        {
            var items = new List<LinkExportItem>
            {
                new LinkExportItem
                {
                    Name = "a'b.mkv", Size = 100,
                    RelativePath = "电影/2026/a'b.mkv",
                    Url = "https://cdn.example.com/x?sign=abc123&st=def456",
                },
                new LinkExportItem
                {
                    Name = "说明.txt", RelativePath = "说明.txt",
                    Url = "https://cdn.example.com/y",
                },
                new LinkExportItem { Name = "无链文件", Url = "" },
                new LinkExportItem
                {
                    Name = "passwd", RelativePath = "../../etc/passwd",
                    Url = "https://cdn.example.com/z",
                },
            };

            string txt = LinkExportText.Build("txt", items);
            Check("export.txt_tab", txt.Contains("电影/2026/a'b.mkv\thttps://cdn.example.com/x"));
            Check("export.header_warns", txt.Contains("过期") && txt.Contains("敏感"));
            Check("export.no_cookie", !txt.Contains("__puus") && !txt.Contains("Cookie:"));
            Check("export.skips_no_url", !txt.Contains("无链文件"));

            string urls = LinkExportText.Build("urls", items);
            Check("export.urls_lines",
                urls.Contains("\nhttps://cdn.example.com/y\n")
                && !urls.Contains("说明.txt\t"));

            string curl = LinkExportText.Build("curl", items);
            Check("export.curl_shebang_flags",
                curl.StartsWith("#!/bin/sh")
                && curl.Contains("curl -L -C - --create-dirs -o "));
            Check("export.curl_shell_escape",
                curl.Contains("'电影/2026/a'\\''b.mkv'"), curl);
            Check("export.curl_traversal_safe",
                curl.Contains("-o 'etc/passwd'") && !curl.Contains(".."));

            string aria2 = LinkExportText.Build("aria2", items);
            Check("export.aria2_dir_out",
                aria2.Contains("https://cdn.example.com/x?sign=abc123&st=def456\n"
                    + "  dir=电影/2026\n  out=a'b.mkv"));
            Check("export.aria2_root_no_dir",
                aria2.Contains("https://cdn.example.com/y\n  out=说明.txt"));

            Check("export.shell_quote",
                LinkExportText.ShellQuote("a'b") == "'a'\\''b'"
                && LinkExportText.ShellQuote("") == "''");
            Check("export.filenames",
                LinkExportText.FileNameFor("txt") == "gezi-links.txt"
                && LinkExportText.FileNameFor("urls") == "gezi-links.txt"
                && LinkExportText.FileNameFor("curl") == "gezi-links.sh"
                && LinkExportText.FileNameFor("aria2") == "gezi-links.aria2");
            bool threw = false;
            try { LinkExportText.Build("zip", items); }
            catch (ArgumentException) { threw = true; }
            Check("export.bad_format_throws", threw && !LinkExportText.IsSupported("zip"));
        }

        // ── WebLog ────────────────────────────────────────────────────
        private static void TestWebLog()
        {
            var log = new WebLog();
            for (int i = 0; i < WebLog.Capacity + 5; i++)
                log.Info("test", "msg " + i);
            Check("weblog.ring_capacity", log.Count == WebLog.Capacity,
                log.Count.ToString());
            var (page, lastSeq, total) = log.Query(0, null, 100000);
            Check("weblog.ring_oldest_dropped",
                page.Count == WebLog.Capacity && page[0].Seq == 6
                && lastSeq == WebLog.Capacity + 5 && total == WebLog.Capacity);

            var log2 = new WebLog();
            log2.Debug("c", "d1");
            var e2 = log2.Info("c", "i1");
            log2.Warn("c", "w1");
            log2.Error("c", "e1");
            // level 过滤 = 该级别及以上
            Check("weblog.level_filter_ge",
                log2.Query(0, "warn").entries.Count == 2
                && log2.Query(0, "info").entries.Count == 3
                && log2.Query(0, "error").entries.Count == 1
                && log2.Query(0, "").entries.Count == 4
                && log2.Query(0, "bogus").entries.Count == 4);
            // 增量拉取
            var inc = log2.Query(e2.Seq, null, 500);
            Check("weblog.incremental",
                inc.entries.Count == 2 && inc.entries[0].Message == "w1"
                && inc.lastSeq == 4);
            Check("weblog.limit", log2.Query(0, null, 2).entries.Count == 2);

            // 脱敏：直链签名 + pwd + 提取码文案 + Cookie
            var entry = log2.Info("c",
                "url https://cdn.example.com/f?sign=abcdef123456&st=xyz98765"
                + "&auth_key=key123456 链接 https://pan.quark.cn/s/abc?pwd=secret99"
                + " 提取码：abcd1234 Cookie: __puus=puusvalue123; __pus=pusvalue456");
            Check("weblog.redact_link_sign",
                !entry.Message.Contains("abcdef123456")
                && !entry.Message.Contains("xyz98765")
                && !entry.Message.Contains("key123456"), entry.Message);
            Check("weblog.redact_passcode",
                !entry.Message.Contains("secret99")
                && !entry.Message.Contains("abcd1234")
                && entry.Message.Contains("***"), entry.Message);
            Check("weblog.redact_cookie",
                !entry.Message.Contains("puusvalue123")
                && !entry.Message.Contains("pusvalue456"), entry.Message);
            Check("weblog.redact_idempotent",
                WebLog.RedactExtra(entry.Message) == entry.Message);

            // ILoggerProvider：框架类别只收 warn+，应用类别全收
            var provider = new WebLogLoggerProvider(new WebLog());
            var fw = provider.CreateLogger("Microsoft.AspNetCore.Hosting.Diagnostics");
            var app = provider.CreateLogger("GeZi.Web.DownloadManager");
            Check("weblog.provider_framework_filter",
                !fw.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Information)
                && fw.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Warning)
                && app.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Information));

            long seqBefore = log2.LastSeq;
            log2.Clear();
            var after = log2.Info("c", "after clear");
            Check("weblog.clear_seq_continues",
                log2.Count == 1 && after.Seq == seqBefore + 1);
        }

        // ── 自有目录展开 ──────────────────────────────────────────────
        private static QuarkFileEntry QF(string fid, string name, bool dir = false)
            => new QuarkFileEntry { Fid = fid, Name = name, IsDir = dir, Size = dir ? 0 : 100 };

        private static void TestOwnTreeExpand()
        {
            var fake = new FakeTreeProvider();
            fake.OwnTree["d1"] = new List<QuarkFileEntry>
            {
                QF("d2", "2026", true), QF("f2", "a.mkv"),
            };
            fake.OwnTree["d2"] = new List<QuarkFileEntry> { QF("f3", "b.mkv") };

            var selected = new List<PanFileEntry>
            {
                new PanFileEntry { Fid = "d1", Name = "电影", IsDir = true, RelativePath = "电影" },
                new PanFileEntry { Fid = "f1", Name = "说明.txt", RelativePath = "说明.txt" },
                new PanFileEntry { Fid = "boom", Name = "坏目录", IsDir = true, RelativePath = "坏目录" },
                new PanFileEntry { Fid = "f1", Name = "说明副本.txt", RelativePath = "说明副本.txt" },
                new PanFileEntry { Fid = "f9", Name = "单集.mkv", RelativePath = "合集/单集.mkv" },
            };
            var result = ShareTreeExpander.ExpandOwnAsync(fake, selected)
                .GetAwaiter().GetResult();
            var paths = result.Entries.Select(e => e.RelativePath).ToList();
            Check("owntree.preorder_paths",
                paths.SequenceEqual(new[]
                {
                    "电影", "电影/2026", "电影/2026/b.mkv", "电影/a.mkv",
                    "说明.txt", "坏目录", "合集/单集.mkv",
                }),
                string.Join(" | ", paths));
            Check("owntree.depths",
                result.Entries.First(e => e.RelativePath == "电影/2026/b.mkv").Depth == 2
                && result.Entries.First(e => e.RelativePath == "合集/单集.mkv").Depth == 1);
            Check("owntree.single_dir_error",
                result.Errors.Count == 1 && result.Errors[0].RelativePath == "坏目录");
            Check("owntree.dedup_file", result.DuplicatesSkipped == 1
                && !paths.Contains("说明副本.txt"));
            Check("owntree.not_truncated", !result.Truncated);

            // 勾选深层目录：相对路径与深度以勾选项为基准延续
            var deep = ShareTreeExpander.ExpandOwnAsync(fake, new List<PanFileEntry>
            {
                new PanFileEntry
                {
                    Fid = "d1", Name = "电影", IsDir = true,
                    RelativePath = "根目录/电影",
                },
            }).GetAwaiter().GetResult();
            Check("owntree.deep_base_path",
                deep.Entries.Any(e => e.RelativePath == "根目录/电影/2026/b.mkv"
                    && e.Depth == 3),
                string.Join(" | ", deep.Entries.Select(e => e.RelativePath)));

            // 条目上限截断
            var capped = ShareTreeExpander.ExpandOwnAsync(fake, selected,
                new ShareTreeOptions { MaxEntries = 2 }).GetAwaiter().GetResult();
            Check("owntree.max_entries_truncates",
                capped.Truncated && capped.Entries.Count == 2);
        }

        // ── 自有目录过滤/排序 ─────────────────────────────────────────
        private static void TestOwnDriveListFilter()
        {
            var entries = new List<PanFileEntry>
            {
                F("f1", "b.mkv"), F("d1", "zeta", true), F("f2", "A.MKV"),
                F("d2", "Alpha", true), F("f3", "说明.txt"),
            };
            var (total, truncated, page) = OwnDriveList.FilterSortCap(entries, "");
            Check("drivelist.dirs_first_sorted",
                page.Select(e => e.Name).SequenceEqual(new[]
                {
                    "Alpha", "zeta", "A.MKV", "b.mkv", "说明.txt",
                }),
                string.Join(",", page.Select(e => e.Name)));
            Check("drivelist.total", total == 5 && !truncated);

            var kw = OwnDriveList.FilterSortCap(entries, "mkv");
            Check("drivelist.keyword_case_insensitive",
                kw.total == 2 && kw.page.All(e => !e.IsDir)
                && kw.page[0].Name == "A.MKV");
            Check("drivelist.keyword_no_match",
                OwnDriveList.FilterSortCap(entries, "不存在").total == 0);

            var cap = OwnDriveList.FilterSortCap(entries, "", 2);
            Check("drivelist.cap_truncates",
                cap.total == 5 && cap.truncated && cap.page.Count == 2);
        }

        // ── 直链批量取链隔离 ──────────────────────────────────────────
        private static void TestLinkFetchFallback()
        {
            var files = new List<PanFileEntry> { F("f1", "a"), F("f2", "b"), F("f3", "c") };

            // 整批成功但缺失 f2 -> f2 给 error，其余正常
            var partial = DownloadManager.FetchLinksWithFallbackAsync(files,
                fs => Task.FromResult<IReadOnlyList<DownloadLink>>(new List<DownloadLink>
                {
                    new DownloadLink { Fid = "f1", DownloadUrl = "https://x/1" },
                    new DownloadLink { Fid = "f3", DownloadUrl = "https://x/3" },
                })).GetAwaiter().GetResult();
            Check("links.batch_partial_missing",
                partial[0].Url == "https://x/1" && partial[2].Url == "https://x/3"
                && partial[1].Url == "" && partial[1].Error.Length > 0);

            // 整批失败 -> 逐条重试，f2 单独失败不拖垮其余
            var isolated = DownloadManager.FetchLinksWithFallbackAsync(files,
                fs =>
                {
                    if (fs.Count > 1)
                        throw new InvalidOperationException("batch boom");
                    if (fs[0].Fid == "f2")
                        throw new InvalidOperationException("f2 boom");
                    return Task.FromResult<IReadOnlyList<DownloadLink>>(
                        new List<DownloadLink>
                        {
                            new DownloadLink
                            {
                                Fid = fs[0].Fid,
                                DownloadUrl = "https://x/" + fs[0].Fid,
                            },
                        });
                }).GetAwaiter().GetResult();
            Check("links.batch_fail_isolated",
                isolated[0].Url == "https://x/f1"
                && isolated[2].Url == "https://x/f3"
                && isolated[1].Url == "" && isolated[1].Error.Contains("f2 boom"));
        }

        // ── own 任务持久化兼容 ────────────────────────────────────────
        private static void TestOwnJobPersistence()
        {
            // 旧 JSON 无 SourceKind -> 默认 share
            var legacy = JsonSerializer.Deserialize<PersistedJob>(
                "{\"Id\":\"old1\",\"ShareId\":\"s1\"}");
            Check("ownjob.legacy_default_share", legacy.SourceKind == "share");

            string dir = Path.Combine(_tmp, "state-own-jobs");
            var state = new GeZiState(dir);
            state.UpsertJob(new PersistedJob
            {
                Id = "own1", Name = "a.mkv", PanKind = "Quark",
                AccountId = "acc1", SourceKind = "own", ShareId = "",
                FileFid = "fid-own", Status = "pending", CreatedAt = 1000,
            });
            var loaded = new GeZiState(dir).ListJobs();
            Check("ownjob.persisted_roundtrip",
                loaded.Count == 1 && loaded[0].SourceKind == "own"
                && loaded[0].FileFid == "fid-own" && loaded[0].ShareId == "");
        }

    }
}
