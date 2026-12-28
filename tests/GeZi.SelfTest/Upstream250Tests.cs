// GeZi —— 上游 v2.5.0 协议/引擎层移植离线自测
// 卡99%收尾自适应阈值 / 限速降并发 / 长度不符不重试 / 提取码误标 /
// UC 长口令 / 百度链接识别 / 迅雷 App 设备号 / 同链 Redirect /
// 续传归档 / 换链单飞 / BlockingIoPool / 写缓存预算注入 / 降速开关 /
// 阿里静默续期无 token / UC Cookie 本地判据。全部假数据，不发真实请求。

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.DownloadEngine.Framework;
using GeZi.DownloadEngine.Resume;
using GeZi.DownloadEngine.Validation;
using GeZi.Providers;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Quark;
using GeZi.Providers.Shared;
using GeZi.Providers.Xunlei;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static void TestUpstream250()
        {
            const long MB = 1024L * 1024;
            const long GB = 1024L * MB;

            // ---- 收尾/停滞自适应阈值（2f9efc9）----
            Check("up250.endgame_floor", DownloadService.EndgameBytesFor(0) == MB);
            Check("up250.endgame_small", DownloadService.EndgameBytesFor(50 * MB) == MB);
            Check("up250.endgame_10gb",
                DownloadService.EndgameBytesFor(10 * GB) > 100 * MB
                && DownloadService.EndgameBytesFor(10 * GB) < 110 * MB);
            Check("up250.endgame_cap", DownloadService.EndgameBytesFor(100 * GB) == 256 * MB);
            Check("up250.stall_1gb", DownloadService.StallAbortSecondsFor(GB) == 126);
            Check("up250.stall_cap", DownloadService.StallAbortSecondsFor(100 * GB) == 360);
            Check("up250.lowspeed_1gb", DownloadService.LowSpeedAbortSecondsFor(GB) == 90);
            Check("up250.lowspeed_cap", DownloadService.LowSpeedAbortSecondsFor(10 * GB) == 180);
            Check("up250.lowspeed_unknown", DownloadService.LowSpeedAbortSecondsFor(0) == 180);
            Check("up250.zerospeed_1gb", DownloadService.ZeroSpeedHealSecondsFor(GB) == 30);
            Check("up250.zerospeed_cap", DownloadService.ZeroSpeedHealSecondsFor(10 * GB) == 60);
            Check("up250.maxremain_floor", DownloadService.MaxRemainingSecondsFor(10 * MB) == 900);
            Check("up250.maxremain_100mb", DownloadService.MaxRemainingSecondsFor(100 * MB) == 3000);
            Check("up250.maxremain_cap", DownloadService.MaxRemainingSecondsFor(GB) == 3600);

            // ---- 限速降并发目标（606e041）----
            Check("up250.throttle_quark512",
                DownloadService.ThrottleReducedCapFor((int)PanKind.Quark, 512) == 128);
            Check("up250.throttle_quark_floor",
                DownloadService.ThrottleReducedCapFor((int)PanKind.Quark, 128) == 64);
            Check("up250.throttle_uc512",
                DownloadService.ThrottleReducedCapFor((int)PanKind.Uc, 512) == 128);
            Check("up250.throttle_aliyun64",
                DownloadService.ThrottleReducedCapFor((int)PanKind.Aliyun, 64) == 32);
            Check("up250.throttle_xunlei_unchanged",
                DownloadService.ThrottleReducedCapFor((int)PanKind.Xunlei, 16) == 16);
            Check("up250.throttle_zero",
                DownloadService.ThrottleReducedCapFor((int)PanKind.Quark, 0) == 0);

            // ---- 长度不符不重试（601878c）----
            Check("up250.retry_length_mismatch",
                !RetryPolicy.IsRetryableFailure("下载完成但长度不符（期望 100 字节，实际 90 字节）"));
            Check("up250.retry_preview_stream",
                !RetryPolicy.IsRetryableFailure("直链返回的是预览流，小于网盘列表大小"));
            Check("up250.retry_truncated",
                !RetryPolicy.IsRetryableFailure("服务端返回截断内容"));
            Check("up250.retry_empty_conservative", RetryPolicy.IsRetryableFailure(""));

            // ---- 提取码错误不判失效（be4a051/3883e8b）----
            Check("up250.passcode_not_invalid",
                !ShareProbeClassifier.LooksInvalidByWording("提取码错误，请重试"));
            Check("up250.share_invalid_still_invalid",
                ShareProbeClassifier.LooksInvalidByWording("该分享已失效"));
            Check("up250.passcode_access_code",
                ShareProbeClassifier.LooksPasscodeError("access_code invalid"));
            Check("up250.passcode_missing_not_error",
                !ShareProbeClassifier.LooksPasscodeError("请输入提取码"));
            Check("up250.passcode_probe_unknown",
                ShareProbeClassifier.FromApiException(
                    new QuarkApiException("提取码不正确"), "夸克云盘").Status
                == ShareProbeStatus.Unknown);

            // ---- UC 长口令形态（fd63005）----
            Check("up250.uc_kouling",
                ShareCommandResolver.LooksLikeCommand("/~U_CabcDEF123_-xyz~:/"));
            Check("up250.uc_kouling_bare",
                ShareCommandResolver.LooksLikeCommand("~U_CabcDEF123_-xyz~"));

            // ---- 百度链接识别（cf0f5a4 #17）----
            Check("up250.baidu_unsupported",
                PanUrlParser.IsUnsupportedPanLink("https://pan.baidu.com/s/1abcDEF"));
            Check("up250.quark_supported",
                !PanUrlParser.IsUnsupportedPanLink("https://pan.quark.cn/s/abc123"));

            // ---- 迅雷 App 设备号（897dd6c）----
            const string appId = "0123456789abcdef0123456789abcdef";
            Check("up250.xunlei_app_id_derived",
                new XunleiClient(deviceId: appId).AppDeviceId == appId);
            Check("up250.xunlei_web_id_not_app",
                new XunleiClient(deviceId: "wdi10.abcdef0123456789").AppDeviceId == "");
            Check("up250.xunlei_app_id_explicit",
                new XunleiClient(deviceId: "wdi10.abcdef0123456789", appDeviceId: appId).AppDeviceId == appId);

            var cred = new PanCredential { XunleiAppDeviceId = appId };
            Check("up250.cred_clone_app_id", cred.Clone().XunleiAppDeviceId == appId);
            var cred2 = new PanCredential();
            cred2.MergeNonEmptyFrom(cred);
            Check("up250.cred_merge_app_id", cred2.XunleiAppDeviceId == appId);

            // ---- 同链 Redirect 返回 false（0591f31）----
            var req = new Request("https://cdn.example.com/file.bin?sig=1");
            Check("up250.redirect_same", !req.Redirect("https://cdn.example.com/file.bin?sig=1"));
            Check("up250.redirect_diff", req.Redirect("https://cdn.example.com/file.bin?sig=2"));

            // ---- 校验失败可续传（216fceb）----
            var outcome = VerifyOutcome.FailResumable("md5", "覆盖不全");
            Check("up250.verify_resumable", !outcome.Ok && outcome.Resumable);

            // ---- Chunk 0 B/s 强制换连接标志（2f9efc9）----
            var chunk = new Chunk(0, 1024);
            chunk.RequestZeroSpeedReconnect();
            Check("up250.chunk_zero_take", chunk.TakeZeroSpeedReconnect());
            Check("up250.chunk_zero_take_once", !chunk.TakeZeroSpeedReconnect());

            // ---- 降速自愈开关（2481198）----
            Check("up250.heal_disabled",
                PanHealPolicy.ActionFor((int)PanKind.Quark, false) == SlowHealAction.None);
            Check("up250.heal_enabled",
                PanHealPolicy.ActionFor((int)PanKind.Quark, true) == SlowHealAction.HotSwitchLink);

            // ---- 写缓存预算注入（cf0f5a4）----
            int savedTasks = DownloadSizing.PlannedTasks;
            long savedBudget = DownloadSizing.ConfiguredMemoryBudgetBytes;
            try
            {
                DownloadSizing.PlannedTasks = 1;
                DownloadSizing.ConfiguredMemoryBudgetBytes = 20 * MB;
                Check("up250.mem_budget_configured",
                    DownloadSizing.MemoryBufferBytes(false) == 20 * MB);
            }
            finally
            {
                DownloadSizing.PlannedTasks = savedTasks;
                DownloadSizing.ConfiguredMemoryBudgetBytes = savedBudget;
            }

            // ---- 续传归档不删除（e4594b0）----
            string dir = Path.Combine(Path.GetTempPath(),
                "gezi-up250-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string key = Path.Combine(dir, "movie.mkv");
                File.WriteAllText(key + ".geziresume", "state");
                FileResumeStore.Instance.ArchiveAsync(key, "test", CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check("up250.resume_archived_gone", !File.Exists(key + ".geziresume"));
                Check("up250.resume_archived_kept",
                    Directory.GetFiles(dir, "*.geziresume.stale-*").Length == 1);
                // 不存在时归档是 no-op，不抛
                FileResumeStore.Instance.ArchiveAsync(key, "test", CancellationToken.None)
                    .GetAwaiter().GetResult();
                Check("up250.resume_archive_noop", true);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }

            // ---- 换链单飞（0591f31）----
            int refreshCalls = 0;
            var cfg = new DownloadConfiguration
            {
                LinkRefresher = async cancel =>
                {
                    Interlocked.Increment(ref refreshCalls);
                    await Task.Delay(200, cancel).ConfigureAwait(false);
                    return "https://cdn.example.com/fresh";
                },
            };
            var t1 = cfg.TryRefreshLinkAsync(CancellationToken.None);
            var t2 = cfg.TryRefreshLinkAsync(CancellationToken.None);
            string[] links = Task.WhenAll(t1, t2).GetAwaiter().GetResult();
            Check("up250.refresh_single_flight",
                refreshCalls == 1 && links[0] == links[1]
                && links[0] == "https://cdn.example.com/fresh",
                "calls=" + refreshCalls);

            // ---- BlockingIoPool（c4a6307）----
            Check("up250.blocking_pool_result",
                BlockingIoPool.RunAsync(() => 42, CancellationToken.None)
                    .GetAwaiter().GetResult() == 42);
            bool cancelled = false;
            try
            {
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    BlockingIoPool.RunAsync(() => 1, cts.Token).GetAwaiter().GetResult();
                }
            }
            catch (OperationCanceledException) { cancelled = true; }
            Check("up250.blocking_pool_cancel", cancelled);

            // ---- 阿里静默续期无 token 直接 false，不发网络（d5b07fe）----
            Check("up250.aliyun_silent_refresh_no_token",
                !new AliyunClient().TrySilentRefreshAsync().GetAwaiter().GetResult());

            // ---- UC Cookie 不完整本地判据，不发网络（cf0f5a4 #65）----
            using (var uc = new QuarkClient("__puus=abc123", PanKind.Uc))
            {
                var v = uc.ValidateAsync().GetAwaiter().GetResult();
                Check("up250.uc_cookie_incomplete", !v.ok);
            }
        }
    }
}
