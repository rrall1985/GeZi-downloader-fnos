// GeZi Web 0.0.13 八网盘整合回归（假数据，不发网络请求）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers;
using GeZi.Providers.Shared;
using GeZi.Web;
using GeZi.DownloadEngine.Framework;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static void TestIntegration013()
        {
            Check("i013.enum_values",
                (int)PanKind.Quark == 0 && (int)PanKind.Uc == 1
                && (int)PanKind.Aliyun == 2 && (int)PanKind.Xunlei == 3
                && (int)PanKind.C139 == 4 && (int)PanKind.Pan115 == 5
                && (int)PanKind.Tianyi == 6 && (int)PanKind.PikPak == 7);
            Check("i013.registry_all8", PanProviderRegistry.All.Length == 8);
            Check("i013.display_names",
                PanUrlParser.DisplayNameOf(PanKind.C139) == "移动云盘"
                && PanUrlParser.DisplayNameOf(PanKind.Pan115) == "115网盘"
                && PanUrlParser.DisplayNameOf(PanKind.Tianyi) == "天翼云盘"
                && PanUrlParser.DisplayNameOf(PanKind.PikPak) == "PikPak");
            var tianyi = PanUrlParser.Parse(
                "https://cloud.189.cn/web/share?code=AbC123xYz&accessCode=9f8e");
            Check("i013.parse_tianyi",
                tianyi != null && tianyi.Kind == PanKind.Tianyi
                && tianyi.ShareId == "AbC123xYz" && tianyi.Passcode == "9f8e");
            var settings = new GeZiSettings();
            Check("i013.settings_defaults",
                settings.Pan115Concurrency == 2048
                && settings.TianyiConcurrency == 32);
                    Check("i013.pan_count", PanConnBudget.PanCount == 8
                && PanConnBudget.NormalizePanKind(7) == 7
                && PanConnBudget.NormalizePanKind(8) == 0
                && PanConnBudget.BudgetFor(5) == PanConnBudget.Pan115
                && PanConnBudget.BudgetFor(6) == PanConnBudget.Tianyi);
            Check("i013.provider_kinds",
                !LinkRoutePolicy.IsProviderKind(PanKind.Quark)
                && !LinkRoutePolicy.IsProviderKind(PanKind.Uc)
                && LinkRoutePolicy.IsProviderKind(PanKind.C139)
                && LinkRoutePolicy.IsProviderKind(PanKind.Pan115)
                && LinkRoutePolicy.IsProviderKind(PanKind.Tianyi)
                && LinkRoutePolicy.IsProviderKind(PanKind.PikPak));
            foreach (var kind in PanProviderRegistry.All)
            {
                Check("i013.hint_" + kind,
                    !string.IsNullOrEmpty(PanProviderRegistry.CredentialHint(kind)));
                using (var prov = PanProviderRegistry.Create(kind, new PanCredential()))
                {
                    Check("i013.create_" + kind,
                        prov != null && prov.Kind == kind && !prov.IsLoggedIn
                        && !string.IsNullOrEmpty(prov.DisplayName));
                }
            }
            var cred = new PanCredential
            {
                C139Cookie = "authorization=fake139",
                Pan115Cookie = "UID=1_a; CID=fake; SEID=fake",
                TianyiCookie = "COOKIE_LOGIN_USER=fake189",
                PikPakRefreshToken = "pprt:fake-rt",
                PikPakDeviceId = "0123456789abcdef0123456789abcdef",
            };
            var clone = cred.Clone();
            Check("i013.cred_clone",
                clone.C139Cookie == cred.C139Cookie
                && clone.Pan115Cookie == cred.Pan115Cookie
                && clone.TianyiCookie == cred.TianyiCookie
                && clone.PikPakRefreshToken == cred.PikPakRefreshToken
                && clone.PikPakDeviceId == cred.PikPakDeviceId
                && cred.HasAny);
            var merged = new PanCredential { TianyiCookie = "COOKIE_LOGIN_USER=old" };
            var changed = merged.MergeNonEmptyFrom(new PanCredential
            {
                TianyiCookie = "COOKIE_LOGIN_USER=new",
                PikPakRefreshToken = "pprt:new-rt",
            });
            Check("i013.cred_merge",
                changed.Contains("TianyiCookie")
                && changed.Contains("PikPakRefreshToken")
                && merged.TianyiCookie == "COOKIE_LOGIN_USER=new");
            Check("i013.cred_merge_empty_noop",
                merged.MergeNonEmptyFrom(new PanCredential()).Count == 0
                && merged.TianyiCookie == "COOKIE_LOGIN_USER=new");
            using (var prov = PanProviderRegistry.Create(PanKind.Pan115, cred))
            {
                var snap = CredentialSnapshot.FromProvider(prov);
                Check("i013.snapshot_115", snap != null
                    && snap.Pan115Cookie.Contains("UID=1_a"));
                Check("i013.subscribe_115",
                    CredentialSnapshot.SubscribeChanged(prov, () => { }) != null);
            }
            using (var prov = PanProviderRegistry.Create(PanKind.Tianyi, cred))
            {
                var snap = CredentialSnapshot.FromProvider(prov);
                Check("i013.snapshot_tianyi", snap != null
                    && snap.TianyiCookie.Contains("COOKIE_LOGIN_USER=fake189"));
            }
            using (var prov = PanProviderRegistry.Create(PanKind.PikPak, cred))
            {
                var snap = CredentialSnapshot.FromProvider(prov);
                Check("i013.snapshot_pikpak", snap != null
                    && snap.PikPakRefreshToken == "pprt:fake-rt"
                    && snap.PikPakDeviceId == cred.PikPakDeviceId);
            }
            using (var prov = PanProviderRegistry.Create(PanKind.C139, cred))
            {
                var snap = CredentialSnapshot.FromProvider(prov);
                Check("i013.snapshot_c139", snap != null
                    && snap.C139Cookie.Contains("authorization=fake139"));
            }
            var tianyiRef = PanUrlParser.Parse(
                "https://cloud.189.cn/web/share?code=AbC123xYz&accessCode=9f8e");
            Check("i013.parse_tianyi_code",
                tianyiRef != null && tianyiRef.Kind == PanKind.Tianyi
                && tianyiRef.ShareId == "AbC123xYz" && tianyiRef.Passcode == "9f8e");
            var pan115 = PanUrlParser.Parse("https://115.com/s/swAbCdEfGh?password=1234");
            Check("i013.parse_115", pan115 != null && pan115.Kind == PanKind.Pan115
                && pan115.ShareId == "swAbCdEfGh" && pan115.Passcode == "1234");
            var pikpak = PanUrlParser.Parse(
                "https://mypikpak.com/s/VOabc12345?pass_code=abcd");
            Check("i013.parse_pikpak", pikpak != null && pikpak.Kind == PanKind.PikPak
                && pikpak.ShareId == "VOabc12345" && pikpak.Passcode == "abcd");
            var c139 = PanUrlParser.Parse(
                "https://yun.139.com/" + "shareweb/#/w/i/AbCdEfGh1234");
            Check("i013.parse_c139", c139 != null && c139.Kind == PanKind.C139
                && c139.ShareId == "AbCdEfGh1234");
            var bare115 = PanUrlParser.Parse("115.com/s/swAbCdEfGh");
            Check("i013.parse_bare_115", bare115 != null
                && bare115.Kind == PanKind.Pan115);
            Check("i013.detect_kind",
                PanUrlParser.DetectKind("yun.139.com") == PanKind.C139
                && PanUrlParser.DetectKind("115cdn.com") == PanKind.Pan115
                && PanUrlParser.DetectKind("cloud.189.cn") == PanKind.Tianyi
                && PanUrlParser.DetectKind("mypikpak.com") == PanKind.PikPak
                && PanUrlParser.DetectKind("115.com.evil.com") == null
                && PanUrlParser.DetectKind("189.cn.evil.com") == null);
            var batch = ShareTextSplitter.Split(
                "https://pan.quark.cn/s/quark1234 提取码: q123\n"
                + "https://115.com/s/swAbCdEfGh?password=1234\n"
                + "cloud.189.cn/t/TianyiCode99 访问码: t999\n"
                + "https://mypikpak.com/s/VOabc12345\n"
                + "yun.139.com/" + "shareweb/#/w/i/AbCdEfGh1234");
            Check("i013.splitter_8pan", batch.Count == 5,
                "count=" + batch.Count + " kinds="
                + string.Join(",", batch.ConvertAll(r => r.Kind.ToString())));
            Check("i013.splitter_kinds",
                batch.Exists(r => r.Kind == PanKind.Pan115)
                && batch.Exists(r => r.Kind == PanKind.Tianyi)
                && batch.Exists(r => r.Kind == PanKind.PikPak)
                && batch.Exists(r => r.Kind == PanKind.C139));
            var p115 = PanClientProfile.For(PanKind.Pan115);
            Check("i013.profile_115", p115.DownloadUserAgent.Contains("115Browser")
                && p115.ForbiddenHeaders.Contains("Authorization"));
            var cfg115 = new DownloadConfiguration();
            DownloadManager.ApplyPanHeaders(cfg115, PanKind.Pan115, "guest=fake");
            Check("i013.dlhdr_115_cookie",
                cfg115.RequestConfiguration.Headers["Cookie"] == "guest=fake"
                && cfg115.RequestConfiguration.UserAgent.Contains("115Browser"));
            foreach (var kind in new[] { PanKind.C139, PanKind.Tianyi, PanKind.PikPak })
            {
                var cfg = new DownloadConfiguration();
                cfg.RequestConfiguration = new RequestConfiguration();
                cfg.RequestConfiguration.Headers["Cookie"] = "should-not-send";
                cfg.RequestConfiguration.Headers["Authorization"] = "fake-value";
                DownloadManager.ApplyPanHeaders(cfg, kind, "should-not-send");
                var headers = cfg.RequestConfiguration.Headers;
                Check("i013.dlhdr_no_cred_" + kind,
                    headers["Cookie"] == null && headers["Authorization"] == null);
            }
            var cfgPik = new DownloadConfiguration();
            DownloadManager.ApplyPanHeaders(cfgPik, PanKind.PikPak, "");
            Check("i013.dlhdr_pikpak_ua_only",
                cfgPik.RequestConfiguration.UserAgent.StartsWith("ANDROID-")
                && string.IsNullOrEmpty(cfgPik.RequestConfiguration.Referer)
                && cfgPik.RequestConfiguration.Headers["Origin"] == null);
            var link = new DownloadLink { GuestCookie = "g=1", MaxConnections = 4 };
            Check("i013.link_fields", link.GuestCookie == "g=1"
                && link.MaxConnections == 4);
            Check("i013.settings_for",
                settings.PanConcurrencyFor("Pan115") == 2048
                && settings.PanConcurrencyFor("Tianyi") == 32
                && settings.PanConcurrencyFor("C139") == 64
                && settings.PanConcurrencyFor("PikPak") == 64);
            foreach (var kind in new[]
                     { PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak })
            {
                var pj = new PersistedJob { Id = "x", PanKind = kind.ToString() };
                Check("i013.persisted_kind_" + kind,
                    Enum.TryParse<PanKind>(pj.PanKind, true, out var back)
                    && back == kind);
            }
        }
    }
}
