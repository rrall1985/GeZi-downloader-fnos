// GeZi —— 工程加固批次（0.0.4）离线自测
// DiskMedia Windows 路径 / QrDecoder(StbImageSharp) / 网关信任边界 /
// 检查更新版本解析 / 预览路径穿越 / 诊断包脱敏。全部假数据，不发真实请求。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.DownloadEngine.Storage;
using GeZi.Providers.Qr;
using GeZi.Providers;
using GeZi.Providers.Shared;
using GeZi.Services;
using GeZi.Web;

namespace GeZi.SelfTest
{
    internal static partial class Program
    {
        private static void TestDiskMediaWindowsPaths()
        {
            if (OperatingSystem.IsWindows())
            {
                Console.WriteLine("SKIP disk.win_paths（Windows 宿主不适用）");
                return;
            }
            Check("disk.win_unc_unknown",
                DiskMedia.DetectForPath(@"\\server\share\a.bin") == DiskMediaKind.Unknown);
            Check("disk.win_unc_slash_unknown",
                DiskMedia.DetectForPath("//server/share/a.bin") == DiskMediaKind.Unknown);
            Check("disk.win_drive_backslash_unknown",
                DiskMedia.DetectForPath(@"C:\Users\Public\a.bin") == DiskMediaKind.Unknown);
            Check("disk.win_drive_slash_unknown",
                DiskMedia.DetectForPath("c:/Users/Public/a.bin") == DiskMediaKind.Unknown);
            Check("disk.win_drive_treats_hdd",
                DiskMedia.TreatsAsHdd(@"D:\downloads\a.bin"));
            Check("disk.win_unc_auto_sequential",
                DiskMedia.AutoModeForPath(@"\\server\share\a.bin") == StorageMode.Sequential);
            Check("disk.win_drive_auto_sequential",
                DiskMedia.AutoModeForPath(@"C:\a.bin") == StorageMode.Sequential);
            Check("disk.posix_not_windows_style",
                !DiskMedia.IsWindowsStylePath("/vol1/downloads/a.bin")
                && !DiskMedia.IsWindowsStylePath("relative/a.bin"));
        }

        private static void TestQrDecoderStb()
        {
            // 现场用 QrEncoder 生成矩阵 -> 写成灰度 PNG -> QrDecoder 解回原文，
            // 验证 StbImageSharp 替代 ImageSharp 后解码链完整。
            string text = "https://example.com/gezi-qr-test";
            bool[,] matrix = QrEncoder.Encode(text);
            byte[] png = RenderQrPng(matrix, scale: 8, quiet: 4);
            var result = QrDecoder.DecodeBytes(png);
            Check("qr.stb_png_roundtrip", result.Ok && result.Text == text,
                "ok=" + result.Ok + " text=" + (result.Text ?? "") + " err=" + (result.Error ?? ""));
            Check("qr.stb_garbage_fails", !QrDecoder.DecodeBytes(new byte[] { 1, 2, 3 }).Ok);
            Check("qr.stb_empty_fails", !QrDecoder.DecodeBytes(null).Ok);
        }

        private static byte[] RenderQrPng(bool[,] matrix, int scale, int quiet)
        {
            int modules = matrix.GetLength(0);
            int size = (modules + quiet * 2) * scale;
            // 每行：filter 字节 0 + 灰度像素
            var raw = new MemoryStream();
            for (int y = 0; y < size; y++)
            {
                raw.WriteByte(0);
                int my = y / scale - quiet;
                for (int x = 0; x < size; x++)
                {
                    int mx = x / scale - quiet;
                    bool dark = mx >= 0 && my >= 0 && mx < modules && my < modules
                        && matrix[my, mx];
                    raw.WriteByte(dark ? (byte)0 : (byte)255);
                }
            }
            byte[] idat;
            using (var ms = new MemoryStream())
            {
                using (var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                    zlib.Write(raw.ToArray(), 0, (int)raw.Length);
                idat = ms.ToArray();
            }
            using (var png = new MemoryStream())
            {
                png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
                var ihdr = new MemoryStream();
                WriteBE32(ihdr, size); WriteBE32(ihdr, size);
                ihdr.WriteByte(8); // bit depth
                ihdr.WriteByte(0); // color type grayscale
                ihdr.WriteByte(0); ihdr.WriteByte(0); ihdr.WriteByte(0);
                WriteChunk(png, "IHDR", ihdr.ToArray());
                WriteChunk(png, "IDAT", idat);
                WriteChunk(png, "IEND", Array.Empty<byte>());
                return png.ToArray();
            }
        }

        private static void WriteBE32(Stream s, int v)
        {
            s.WriteByte((byte)(v >> 24)); s.WriteByte((byte)(v >> 16));
            s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v);
        }

        private static void WriteChunk(Stream s, string type, byte[] data)
        {
            WriteBE32(s, data.Length);
            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            s.Write(typeBytes, 0, 4);
            s.Write(data, 0, data.Length);
            uint crc = 0xFFFFFFFF;
            foreach (byte b in typeBytes) crc = CrcStep(crc, b);
            foreach (byte b in data) crc = CrcStep(crc, b);
            WriteBE32(s, (int)(crc ^ 0xFFFFFFFF));
        }

        private static uint CrcStep(uint crc, byte b)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            return crc;
        }

        private static void TestGatewayAuth()
        {
            // 只有 Unix socket（LocalIpAddress=null）+ X-Trim-Userid 才可信
            Check("gateway.unix_with_header_trusted",
                GatewayAuth.IsTrustedGatewayRequest(true, null));
            Check("gateway.tcp_with_header_not_trusted",
                !GatewayAuth.IsTrustedGatewayRequest(true, IPAddress.Parse("192.168.1.10")));
            Check("gateway.loopback_tcp_not_trusted",
                !GatewayAuth.IsTrustedGatewayRequest(true, IPAddress.Loopback));
            Check("gateway.unix_without_header_not_trusted",
                !GatewayAuth.IsTrustedGatewayRequest(false, null));

            Check("gateway.socket_mode_default_666",
                GatewayAuth.TryParseSocketMode(null, out var m1)
                && Convert.ToString((int)m1, 8) == "666");
            Check("gateway.socket_mode_666_override",
                GatewayAuth.TryParseSocketMode("666", out var m2)
                && Convert.ToString((int)m2, 8) == "666");
            Check("gateway.socket_mode_invalid_fallback",
                !GatewayAuth.TryParseSocketMode("999", out var m3)
                && Convert.ToString((int)m3, 8) == "666");
            Check("gateway.socket_mode_garbage_fallback",
                !GatewayAuth.TryParseSocketMode("abc", out _));
        }

        private static void TestUpdateCheckParse()
        {
            Check("update.version_v_prefix",
                UpdateVersion.TryParse("v0.0.4", out var v1) && v1.ToString() == "0.0.4");
            Check("update.version_plain",
                UpdateVersion.TryParse("0.0.10", out var v2)
                && v2.CompareTo(v1) > 0);
            Check("update.version_prerelease_lower",
                UpdateVersion.TryParse("v0.0.5-beta.1", out var v3)
                && UpdateVersion.TryParse("0.0.5", out var v4)
                && v3.CompareTo(v4) < 0 && v3.CompareTo(v1) > 0);
            Check("update.version_build_metadata_ignored",
                UpdateVersion.TryParse("v1.2.3+build.9", out var v5)
                && v5.ToString() == "1.2.3");
            Check("update.version_garbage_rejected",
                !UpdateVersion.TryParse("release-x", out _));

            string json = "{\"tag_name\":\"v0.0.5\",\"name\":\"GeZi v0.0.5\","
                + "\"html_url\":\"https://github.com/rrall1985/GeZi-downloader-fnos/releases/tag/v0.0.5\","
                + "\"published_at\":\"2026-12-28T00:00:00Z\",\"body\":\"notes\","
                + "\"assets\":[{\"name\":\"gezi-downloader.fpk\",\"size\":123,"
                + "\"browser_download_url\":\"https://example.com/gezi-downloader.fpk\"}]}";
            var rel = GitHubReleaseChecker.Parse(json);
            Check("update.release_parse_fpk_asset",
                rel != null && rel.Version.ToString() == "0.0.5"
                && rel.AssetName == "gezi-downloader.fpk"
                && rel.HtmlUrl.Contains("/releases/tag/v0.0.5"));
            Check("update.release_bad_tag_null",
                GitHubReleaseChecker.Parse("{\"tag_name\":\"nightly\"}") == null);
        }

        private static void TestPreviewPathGuard()
        {
            string oldRoot = Environment.GetEnvironmentVariable("GEZI_DOWNLOAD_ROOT");
            string root = Path.Combine(_tmp, "preview-root");
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            File.WriteAllBytes(Path.Combine(root, "sub", "movie.mp4"), new byte[16]);
            try
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", root);
                var ok = new DownloadJob { Name = "movie.mp4", DestDir = "sub" };
                Check("preview.path_ok",
                    DownloadManager.TryResolveJobPath(ok, out string full, out _)
                    && full == Path.Combine(root, "sub", "movie.mp4"));
                var traversalDir = new DownloadJob { Name = "passwd", DestDir = "../../etc" };
                Check("preview.traversal_dir_rejected",
                    !DownloadManager.TryResolveJobPath(traversalDir, out _, out string e1)
                    && e1.Length > 0);
                var traversalName = new DownloadJob { Name = "../../etc/passwd", DestDir = "" };
                Check("preview.traversal_name_rejected",
                    !DownloadManager.TryResolveJobPath(traversalName, out _, out _));
                var backslashName = new DownloadJob { Name = @"..\secret.txt", DestDir = "" };
                Check("preview.backslash_name_rejected",
                    !DownloadManager.TryResolveJobPath(backslashName, out _, out _));

                Check("preview.mp4_previewable", DownloadManager.IsPreviewableVideo("a.MP4"));
                Check("preview.mkv_previewable", DownloadManager.IsPreviewableVideo("a.mkv"));
                Check("preview.zip_not_previewable", !DownloadManager.IsPreviewableVideo("a.zip"));
                Check("preview.content_type_mp4",
                    DownloadManager.PreviewContentType("a.mp4") == "video/mp4");
                Check("preview.content_type_webm",
                    DownloadManager.PreviewContentType("a.webm") == "video/webm");
                Check("preview.content_type_mov",
                    DownloadManager.PreviewContentType("a.mov") == "video/quicktime");
            }
            finally
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", oldRoot);
            }
        }

        private static void TestDiagnosticsRedaction()
        {
            string dir = Path.Combine(_tmp, "state-diag-redact");
            var state = new GeZiState(dir);
            state.UpsertAccount(PanKind.Quark, null, "诊断测试账号",
                new PanCredential { QuarkCookie = "__pus=SECRET_PUS_VALUE; __puus=SECRET_PUUS_VALUE" });
            WebLog.Instance.Info("test",
                "模拟日志 Cookie: __pus=SECRET_PUS_VALUE token=SECRET_TOKEN_VALUE");
            byte[] zipBytes = GeZi.Web.DiagnosticsPack.Build("0.0.4", state, null);
            var all = new StringBuilder();
            using (var ms = new MemoryStream(zipBytes))
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
                        all.Append(reader.ReadToEnd());
                }
            }
            string text = all.ToString();
            Check("diag.no_cookie_secret",
                !text.Contains("SECRET_PUS_VALUE") && !text.Contains("SECRET_PUUS_VALUE"));
            Check("diag.no_token_secret", !text.Contains("SECRET_TOKEN_VALUE"));
            // 状态文件落盘加密：明文不出现
            string raw = File.ReadAllText(Path.Combine(dir, "gezi.state.json"));
            Check("diag.state_encrypted_at_rest",
                !raw.Contains("SECRET_PUS_VALUE") && !raw.Contains("SECRET_PUUS_VALUE"));
        }
    }
}
