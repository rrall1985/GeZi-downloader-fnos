// GeZi —— 多网盘下载器 (Linux/.NET 8 版)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// Linux 上不存在 WebView2 / Windows 注册表；保留公开 API 供上游自测与调用方兼容。
// 登录改为「夸克扫码登录（OpenSSL 通道）」与「手动粘贴 Cookie / Token」。

using System;
using System.IO;

namespace GeZi.Core.Support
{
    public static class WebView2Runtime
    {
        public const string BootstrapperUrl =
            "https://developer.microsoft.com/microsoft-edge/webview2/";
        public const string ConsumerDownloadUrl = BootstrapperUrl;

        public static bool IsInstalled => false;

        public static string GetVersion() => "";

        public static string DescribeStatus()
            => "Linux 版不使用 WebView2：夸克支持扫码登录，其余网盘请粘贴 Cookie / Token。";

        public static bool IsValidVersionString(string v)
        {
            var parsed = ParseVersion(v);
            return parsed != null && parsed.Major > 0;
        }

        public static Version ParseVersion(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            string[] parts = v.Trim().Split('.');
            if (parts.Length < 2 || parts.Length > 4) return null;
            int[] nums = new int[4];
            for (int i = 0; i < parts.Length; i++)
                if (!int.TryParse(parts[i], out nums[i])) return null;
            return new Version(nums[0], nums[1], nums[2], nums[3]);
        }

        public static string FormatVersion(string v)
        {
            var parsed = ParseVersion(v);
            return parsed == null ? (v ?? "") : parsed.ToString();
        }

        public static string CreateIsolatedDataFolder(string profileKey = null)
        {
            try
            {
                string dir = Path.Combine(Path.GetTempPath(), "gezi-webview2-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch { return null; }
        }

        public static void TryCleanupFolder(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return;
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
            catch { }
        }
    }
}
