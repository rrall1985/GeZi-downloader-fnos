// GeZi —— 工程加固批次（0.0.4）离线自测
// DiskMedia Windows 路径 / QrDecoder(StbImageSharp) / 网关信任边界 /
// 检查更新版本解析 / 预览路径穿越 / 诊断包脱敏。全部假数据，不发真实请求。

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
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

            // 0.0.13：避开 api.github.com 未认证限流 —— 重定向 Location 解析
            Check("update.redirect_tag_absolute",
                GitHubReleaseChecker.ParseTagFromRedirectLocation(
                    "https://github.com/rrall1985/GeZi-downloader-fnos/releases/tag/v0.0.12")
                    == "v0.0.12");
            Check("update.redirect_tag_relative",
                GitHubReleaseChecker.ParseTagFromRedirectLocation(
                    "/rrall1985/GeZi-downloader-fnos/releases/tag/v0.0.13")
                    == "v0.0.13");
            Check("update.redirect_no_tag_null",
                GitHubReleaseChecker.ParseTagFromRedirectLocation(
                    "https://github.com/rrall1985/GeZi-downloader-fnos/releases")
                    == null
                && GitHubReleaseChecker.ParseTagFromRedirectLocation("") == null
                && GitHubReleaseChecker.ParseTagFromRedirectLocation(null) == null);
            var fromTag = GitHubReleaseChecker.BuildReleaseFromTag("v0.0.13",
                "https://github.com/rrall1985/GeZi-downloader-fnos/releases/tag/v0.0.13");
            Check("update.build_from_tag",
                fromTag != null && fromTag.Version.ToString() == "0.0.13"
                && fromTag.HtmlUrl.Contains("/releases/tag/v0.0.13"));
            Check("update.build_from_bad_tag_null",
                GitHubReleaseChecker.BuildReleaseFromTag("nightly", "") == null);

            // releases.atom 首条解析
            string atom = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                + "<feed xmlns=\"http://www.w3.org/2005/Atom\">"
                + "<entry><title>GeZi v0.0.13</title>"
                + "<link rel=\"alternate\" type=\"text/html\" "
                + "href=\"https://github.com/rrall1985/GeZi-downloader-fnos/releases/tag/v0.0.13\"/>"
                + "<updated>2026-12-28T08:00:00Z</updated></entry>"
                + "<entry><title>GeZi v0.0.12</title>"
                + "<link rel=\"alternate\" type=\"text/html\" "
                + "href=\"https://github.com/rrall1985/GeZi-downloader-fnos/releases/tag/v0.0.12\"/>"
                + "<updated>2026-12-27T08:00:00Z</updated></entry></feed>";
            var atomRel = GitHubReleaseChecker.ParseAtom(atom);
            Check("update.atom_first_entry",
                atomRel != null && atomRel.Version.ToString() == "0.0.13"
                && atomRel.Title == "GeZi v0.0.13"
                && atomRel.PublishedAt != null);
            Check("update.atom_garbage_null",
                GitHubReleaseChecker.ParseAtom("") == null
                && GitHubReleaseChecker.ParseAtom("<feed></feed>") == null);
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

        // 设置页保存目录浏览/新建：穿越、绝对路径、符号链接逃逸、
        // 名称校验、只列目录。全部临时目录假数据。
        private static void TestDirBrowser()
        {
            string root = Path.Combine(_tmp, "browse-root");
            string outside = Path.Combine(_tmp, "browse-outside");
            Directory.CreateDirectory(Path.Combine(root, "电影", "4K原盘"));
            Directory.CreateDirectory(Path.Combine(root, "音乐"));
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(root, "a.txt"), "x");
            File.WriteAllText(Path.Combine(root, "电影", "movie.mkv"), "x");
            bool linksOk = true;
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(root, "escape"), outside);
                Directory.CreateSymbolicLink(Path.Combine(root, "inside-link"),
                    Path.Combine(root, "电影"));
                Directory.CreateSymbolicLink(Path.Combine(root, "broken"),
                    Path.Combine(root, "no-such-target"));
            }
            catch { linksOk = false; }

            bool ThrowsArg(Action a)
            {
                try { a(); return false; }
                catch (ArgumentException) { return true; }
            }
            JsonElement Json(object o) =>
                JsonDocument.Parse(JsonSerializer.Serialize(o)).RootElement.Clone();

            // 相对路径归一化与穿越拒绝
            Check("dirbrowse.normalize_root",
                DownloadDirBrowser.NormalizeRelative(null) == ""
                && DownloadDirBrowser.NormalizeRelative("  ") == "");
            Check("dirbrowse.normalize_trim",
                DownloadDirBrowser.NormalizeRelative(" 电影/ ") == "电影");
            Check("dirbrowse.reject_dotdot",
                ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("../etc"))
                && ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("电影/../../etc"))
                && ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("..")));
            Check("dirbrowse.reject_absolute",
                ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("/etc"))
                && ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("//server/share"))
                && ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("C:/Windows")));
            Check("dirbrowse.reject_backslash_and_empty_seg",
                ThrowsArg(() => DownloadDirBrowser.NormalizeRelative(@"电影\4K原盘"))
                && ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("电影//4K原盘"))
                && ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("./电影")));
            Check("dirbrowse.reject_control",
                ThrowsArg(() => DownloadDirBrowser.NormalizeRelative("电影\u0001x")));
            Check("dirbrowse.parent_of",
                DownloadDirBrowser.ParentOf("") == null
                && DownloadDirBrowser.ParentOf("电影") == ""
                && DownloadDirBrowser.ParentOf("电影/4K原盘") == "电影");
            Check("dirbrowse.display_path",
                DownloadDirBrowser.DisplayPath("/vol1/downloads", "") == "/vol1/downloads"
                && DownloadDirBrowser.DisplayPath("/vol1/downloads/", "电影")
                    == "/vol1/downloads/电影");

            // 新建名称校验：合法样本
            Check("dirbrowse.name_valid",
                DownloadDirBrowser.ValidateFolderName("新文件夹") == "新文件夹"
                && DownloadDirBrowser.ValidateFolderName("  My Movies 2026 ") == "My Movies 2026"
                && DownloadDirBrowser.ValidateFolderName("电影.合集") == "电影.合集");
            // 新建名称校验：非法样本
            Check("dirbrowse.name_reject_empty_dot",
                ThrowsArg(() => DownloadDirBrowser.ValidateFolderName(""))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("  "))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("."))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("..")));
            Check("dirbrowse.name_reject_separators",
                ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("a/b"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName(@"a\b"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("../x")));
            Check("dirbrowse.name_reject_illegal_chars",
                ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("a:b"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("a?b"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("a*b"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("a|b"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("a\u0002b")));
            Check("dirbrowse.name_reject_reserved",
                ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("CON"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("con.txt"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("LPT1"))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("aux")));
            Check("dirbrowse.name_reject_long_and_trailing_dot",
                ThrowsArg(() => DownloadDirBrowser.ValidateFolderName(new string('a', 129)))
                && ThrowsArg(() => DownloadDirBrowser.ValidateFolderName("name.")));

            // 列举：只含目录不含文件，含面包屑/上级/宿主路径
            var rootDto = Json(DownloadDirBrowser.Browse(root, "/vol1/downloads", ""));
            var names = new List<string>();
            bool escapeAccessible = true, insideAccessible = false;
            foreach (var e in rootDto.GetProperty("entries").EnumerateArray())
            {
                names.Add(e.GetProperty("name").GetString());
                if (e.GetProperty("name").GetString() == "escape")
                    escapeAccessible = e.GetProperty("accessible").GetBoolean();
                if (e.GetProperty("name").GetString() == "inside-link")
                    insideAccessible = e.GetProperty("accessible").GetBoolean();
            }
            Check("dirbrowse.list_dirs_only",
                names.Contains("电影") && names.Contains("音乐")
                && !names.Contains("a.txt"), string.Join(",", names));
            Check("dirbrowse.root_parent_null_display",
                rootDto.GetProperty("parent").ValueKind == JsonValueKind.Null
                && rootDto.GetProperty("displayPath").GetString() == "/vol1/downloads"
                && rootDto.GetProperty("breadcrumbs").GetArrayLength() == 1);
            var subDto = Json(DownloadDirBrowser.Browse(root, "/vol1/downloads", "电影"));
            Check("dirbrowse.sub_list_and_parent",
                subDto.GetProperty("entries").GetArrayLength() == 1
                && subDto.GetProperty("entries")[0].GetProperty("path").GetString()
                    == "电影/4K原盘"
                && subDto.GetProperty("parent").GetString() == ""
                && subDto.GetProperty("displayPath").GetString() == "/vol1/downloads/电影"
                && subDto.GetProperty("breadcrumbs").GetArrayLength() == 2);

            // 浏览穿越/绝对/不存在一律拒绝
            Check("dirbrowse.browse_traversal_rejected",
                ThrowsArg(() => DownloadDirBrowser.Browse(root, root, "../browse-outside"))
                && ThrowsArg(() => DownloadDirBrowser.Browse(root, root, "/etc"))
                && ThrowsArg(() => DownloadDirBrowser.Browse(root, root, "不存在的目录")));

            if (linksOk)
            {
                Check("dirbrowse.symlink_escape_marked_inaccessible", !escapeAccessible);
                Check("dirbrowse.symlink_inside_accessible", insideAccessible);
                Check("dirbrowse.browse_symlink_escape_rejected",
                    ThrowsArg(() => DownloadDirBrowser.Browse(root, root, "escape"))
                    && ThrowsArg(() => DownloadDirBrowser.ResolveUnderRoot(root, "escape/sub")));
                Check("dirbrowse.browse_broken_link_rejected",
                    ThrowsArg(() => DownloadDirBrowser.Browse(root, root, "broken")));
                Check("dirbrowse.symlink_inside_resolves",
                    DownloadDirBrowser.ResolveUnderRoot(root, "inside-link")
                        == Path.GetFullPath(Path.Combine(root, "电影")));
            }
            else
            {
                Console.WriteLine("SKIP dirbrowse.symlink（宿主不支持符号链接）");
            }

            // 新建：成功、重名、与文件同名、非法名、父目录穿越/逃逸
            var created = Json(DownloadDirBrowser.CreateFolder(
                root, "/vol1/downloads", "电影", "纪录片"));
            Check("dirbrowse.mkdir_ok",
                created.GetProperty("path").GetString() == "电影/纪录片"
                && created.GetProperty("displayPath").GetString()
                    == "/vol1/downloads/电影/纪录片"
                && Directory.Exists(Path.Combine(root, "电影", "纪录片")));
            Check("dirbrowse.mkdir_exists_rejected",
                ThrowsArg(() => DownloadDirBrowser.CreateFolder(root, root, "电影", "纪录片"))
                && ThrowsArg(() => DownloadDirBrowser.CreateFolder(root, root, "", "a.txt")));
            Check("dirbrowse.mkdir_invalid_name_rejected",
                ThrowsArg(() => DownloadDirBrowser.CreateFolder(root, root, "", "../evil"))
                && ThrowsArg(() => DownloadDirBrowser.CreateFolder(root, root, "", "CON")));
            Check("dirbrowse.mkdir_parent_traversal_rejected",
                ThrowsArg(() => DownloadDirBrowser.CreateFolder(
                    root, root, "../browse-outside", "evil"))
                && !Directory.Exists(Path.Combine(outside, "evil")));
            if (linksOk)
                Check("dirbrowse.mkdir_parent_symlink_escape_rejected",
                    ThrowsArg(() => DownloadDirBrowser.CreateFolder(
                        root, root, "escape", "evil2"))
                    && !Directory.Exists(Path.Combine(outside, "evil2")));

            // 设置保存：指向根外的符号链接子目录拒绝，正常/未建子目录放行
            string oldRoot = Environment.GetEnvironmentVariable("GEZI_DOWNLOAD_ROOT");
            try
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", root);
                if (linksOk)
                    Check("dirbrowse.settings_symlink_subdir_rejected",
                        ThrowsArg(() => new GeZiSettings { DownloadSubdir = "escape" }
                            .ValidateAndNormalize()));
                var okSettings = new GeZiSettings { DownloadSubdir = "电影/纪录片" };
                okSettings.ValidateAndNormalize();
                var futureSettings = new GeZiSettings { DownloadSubdir = "还没建的目录" };
                futureSettings.ValidateAndNormalize();
                Check("dirbrowse.settings_normal_subdir_ok",
                    okSettings.DownloadSubdir == "电影/纪录片"
                    && futureSettings.DownloadSubdir == "还没建的目录");
            }
            finally
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", oldRoot);
            }

            // ── 多根保存目录（0.0.7）：授权根解析/穿越/旧格式兼容 ──
            string authRoot = Path.Combine(_tmp, "auth-root");
            Directory.CreateDirectory(Path.Combine(authRoot, "电影", "4K"));
            File.WriteAllText(Path.Combine(authRoot, "电影", "a.mkv"), "x");
            if (linksOk)
            {
                try
                {
                    Directory.CreateSymbolicLink(
                        Path.Combine(authRoot, "escape"), outside);
                    File.CreateSymbolicLink(
                        Path.Combine(authRoot, "电影", "evil.mkv"),
                        Path.Combine(outside, "evil.mkv"));
                    File.WriteAllText(Path.Combine(outside, "evil.mkv"), "x");
                }
                catch { linksOk = false; }
            }

            // 存储格式拆分：旧相对 / @id/相对 / @id 根 / @default / 非法
            Check("roots.parse_legacy",
                DownloadRoots.ParseStoredPath("电影/2026") == ("default", "电影/2026")
                && DownloadRoots.ParseStoredPath("") == ("default", "")
                && DownloadRoots.ParseStoredPath(null) == ("default", ""));
            Check("roots.parse_authorized",
                DownloadRoots.ParseStoredPath("@abcd1234/电影")
                    == ("abcd1234", "电影")
                && DownloadRoots.ParseStoredPath("@abcd1234") == ("abcd1234", "")
                && DownloadRoots.ParseStoredPath("@abcd1234/") == ("abcd1234", "")
                && DownloadRoots.ParseStoredPath("@default/电影")
                    == ("default", "电影"));
            Check("roots.parse_invalid_rejected",
                ThrowsArg(() => DownloadRoots.ParseStoredPath("@../etc"))
                && ThrowsArg(() => DownloadRoots.ParseStoredPath("@bad id/x"))
                && ThrowsArg(() => DownloadRoots.ParseStoredPath("@/x"))
                && ThrowsArg(() => DownloadRoots.ParseStoredPath(@"电影\4K")));
            Check("roots.format_stored",
                DownloadRoots.FormatStoredPath("default", "电影") == "电影"
                && DownloadRoots.FormatStoredPath("default", "") == ""
                && DownloadRoots.FormatStoredPath("abcd1234", "电影")
                    == "@abcd1234/电影"
                && DownloadRoots.FormatStoredPath("abcd1234", "") == "@abcd1234");
            Check("roots.clean_relative",
                DownloadRoots.CleanRelative("a/./b//c/") == "a/b/c"
                && ThrowsArg(() => DownloadRoots.CleanRelative("a/../b")));

            // 授权 JSON 解析：合法/去重/非法条目跳过/坏 JSON 不崩
            string authJson = "[{\"id\":\"abcd1234\",\"host\":\"/vol2/电影库\","
                + "\"container\":" + JsonSerializer.Serialize(authRoot) + "},"
                + "{\"id\":\"abcd1234\",\"host\":\"/vol2/重复\"},"
                + "{\"id\":\"default\",\"host\":\"/vol2/冒充默认\"},"
                + "{\"id\":\"bad id\",\"host\":\"/vol2/x\"},"
                + "{\"id\":\"eeee5555\",\"host\":\"relative/path\"},"
                + "{\"id\":\"ffff6666\",\"host\":\"/vol3/未挂载\"}]";
            var parsed = DownloadRoots.ParseAuthorizedJson(authJson);
            Check("roots.parse_json_filters",
                parsed.Count == 2
                && parsed[0].Id == "abcd1234" && parsed[0].Host == "/vol2/电影库"
                && parsed[1].Container == "/mnt/gezi-auth/ffff6666",
                string.Join(",", parsed.Select(x => x.Id)));
            Check("roots.parse_json_garbage",
                DownloadRoots.ParseAuthorizedJson("not json").Count == 0
                && DownloadRoots.ParseAuthorizedJson("").Count == 0
                && DownloadRoots.ParseAuthorizedJson("{}").Count == 0);

            // 根列表：未挂载的授权根被过滤，默认根恒首位
            var roots = DownloadRoots.GetRoots(root, "/vol1/downloads",
                authJson, Directory.Exists);
            Check("roots.list_filters_unmounted",
                roots.Count == 2 && roots[0].IsDefault
                && roots[1].Id == "abcd1234" && roots[1].Label == "电影库"
                && roots[1].DisplayPath == "/vol2/电影库");

            // 输入归一化：显示路径映射 / 最长前缀 / 旧相对 / 存储格式
            Check("roots.normalize_display_path",
                DownloadRoots.NormalizeInput("/vol2/电影库/电影", roots)
                    == ("abcd1234", "电影")
                && DownloadRoots.NormalizeInput("/vol2/电影库", roots)
                    == ("abcd1234", "")
                && DownloadRoots.NormalizeInput("/vol1/downloads/音乐", roots)
                    == ("default", "音乐"));
            var nestedRoots = new List<DownloadRootInfo>
            {
                new() { Id = "default", ContainerPath = root,
                    DisplayPath = "/vol1/downloads", IsDefault = true },
                new() { Id = "nested01", ContainerPath = authRoot,
                    DisplayPath = "/vol1/downloads/电影库" },
            };
            Check("roots.normalize_longest_prefix",
                DownloadRoots.NormalizeInput("/vol1/downloads/电影库/4K", nestedRoots)
                    == ("nested01", "4K")
                && DownloadRoots.NormalizeInput("音乐", roots) == ("default", "音乐")
                && DownloadRoots.NormalizeInput("@abcd1234/电影", roots)
                    == ("abcd1234", "电影"));

            // 解析落点：授权根内 / 旧格式默认根 / 未建尾段词法拼接
            Check("roots.resolve_authorized",
                DownloadRoots.ResolveStoredPath("@abcd1234/电影", roots)
                    == Path.GetFullPath(Path.Combine(authRoot, "电影"))
                && DownloadRoots.ResolveStoredPath("@abcd1234", roots)
                    == Path.GetFullPath(authRoot));
            Check("roots.resolve_legacy_default",
                DownloadRoots.ResolveStoredPath("音乐", roots)
                    == Path.GetFullPath(Path.Combine(root, "音乐"))
                && DownloadRoots.ResolveStoredPath("还没建/子目录", roots)
                    == Path.GetFullPath(Path.Combine(root, "还没建", "子目录")));
            Check("roots.resolve_display_input",
                DownloadRoots.ResolveStoredPath("/vol2/电影库/电影/4K", roots)
                    == Path.GetFullPath(Path.Combine(authRoot, "电影", "4K")));
            // 穿越/未知根一律拒绝，不回退默认根
            Check("roots.resolve_traversal_rejected",
                ThrowsArg(() => DownloadRoots.ResolveStoredPath(
                    "@abcd1234/../browse-outside", roots))
                && ThrowsArg(() => DownloadRoots.ResolveStoredPath(
                    "../browse-outside", roots))
                && ThrowsArg(() => DownloadRoots.ResolveStoredPath(
                    "@unknown1/电影", roots)));
            if (linksOk)
                Check("roots.resolve_symlink_escape_rejected",
                    ThrowsArg(() => DownloadRoots.ResolveStoredPath(
                        "@abcd1234/escape", roots))
                    && ThrowsArg(() => DownloadRoots.ResolveStoredPath(
                        "@abcd1234/escape/sub", roots)));

            // 显示路径互转
            Check("roots.display_roundtrip",
                DownloadRoots.ToDisplayStoredPath("", roots) == ""
                && DownloadRoots.ToDisplayStoredPath("@abcd1234/电影", roots)
                    == "/vol2/电影库/电影"
                && DownloadRoots.ToDisplayStoredPath("音乐", roots)
                    == "/vol1/downloads/音乐"
                && DownloadRoots.ToDisplayStoredPath("@unknown1/电影", roots)
                    == "@unknown1/电影"
                && DownloadRoots.ToDisplayContainerPath(
                    Path.Combine(authRoot, "电影", "a.mkv"), roots)
                    == "/vol2/电影库/电影/a.mkv");

            // 浏览 DTO 根字段：有授权无 hint / 无授权给引导文案
            var browseDto = DownloadDirBrowser.Browse(
                authRoot, "/vol2/电影库", "电影", "电影库");
            DownloadRoots.AddRootFields(browseDto, roots, roots[1], "电影");
            Check("roots.browse_fields",
                (string)browseDto["rootId"] == "abcd1234"
                && (string)browseDto["storedPath"] == "@abcd1234/电影"
                && (bool)browseDto["hasAuthorizedRoots"]
                && (string)browseDto["authorizedHint"] == "");
            var defaultOnly = DownloadRoots.GetRoots(
                root, "/vol1/downloads", "[]", Directory.Exists);
            var hintDto = new Dictionary<string, object>();
            DownloadRoots.AddRootFields(hintDto, defaultOnly, defaultOnly[0], "");
            Check("roots.no_authorized_hint",
                !(bool)hintDto["hasAuthorizedRoots"]
                && ((string)hintDto["authorizedHint"]).Contains("访问权限")
                && ((string)hintDto["authorizedHint"]).Contains("自动重建容器"));

            // ── 地址栏严格解析 + 根列表视图（0.0.8） ──
            // 完整 NAS 路径 → 对应根；相对路径按当前根；空 = 当前根根层
            Check("roots.address_full_path",
                DownloadRoots.ResolveAddressInput("/vol2/电影库/电影/4K", roots)
                    == ("abcd1234", "电影/4K")
                && DownloadRoots.ResolveAddressInput("/vol2/电影库", roots)
                    == ("abcd1234", "")
                && DownloadRoots.ResolveAddressInput("/vol1/downloads/音乐", roots)
                    == ("default", "音乐"));
            Check("roots.address_relative_current_root",
                DownloadRoots.ResolveAddressInput("电影/4K", roots, "abcd1234")
                    == ("abcd1234", "电影/4K")
                && DownloadRoots.ResolveAddressInput("音乐", roots)
                    == ("default", "音乐")
                && DownloadRoots.ResolveAddressInput("", roots, "abcd1234")
                    == ("abcd1234", "")
                && DownloadRoots.ResolveAddressInput("@abcd1234/电影", roots)
                    == ("abcd1234", "电影"));
            // 未授权完整路径拒绝并引导授权（不剥前导 '/' 回退相对）
            string addrErr = null;
            try { DownloadRoots.ResolveAddressInput("/vol9/未授权/电影", roots); }
            catch (ArgumentException ex) { addrErr = ex.Message; }
            Check("roots.address_unauthorized_rejected",
                addrErr != null && addrErr.Contains("未授权")
                && addrErr.Contains("访问权限"));
            Check("roots.address_traversal_rejected",
                ThrowsArg(() => DownloadRoots.ResolveAddressInput(
                    "/vol2/电影库/../etc", roots))
                && ThrowsArg(() => DownloadRoots.ResolveAddressInput(
                    "../etc", roots, "abcd1234"))
                && ThrowsArg(() => DownloadRoots.ResolveAddressInput(
                    "@unknown1/电影", roots))
                && ThrowsArg(() => DownloadRoots.ResolveAddressInput(
                    @"电影\4K", roots)));
            // 不存在目录：解析通过但浏览层中文报错（端点 strict 同口径）
            Check("roots.address_nonexistent_browse_rejected",
                ThrowsArg(() => DownloadDirBrowser.Browse(
                    authRoot, "/vol2/电影库", "不存在的目录", "电影库")));
            // 根层上行到根列表：parent=null 的根层之上是全部根列表
            var rootLevel = DownloadDirBrowser.Browse(
                authRoot, "/vol2/电影库", "", "电影库");
            var rootList = DownloadRoots.RootListDto(roots);
            var rootEntries = (List<object>)rootList["entries"];
            Check("roots.root_list_view",
                rootLevel["parent"] == null
                && (bool)rootList["isRootList"]
                && (string)rootList["rootId"] == DownloadRoots.RootListId
                && rootEntries.Count == 2
                && (bool)rootList["hasAuthorizedRoots"]);
            var singleList = DownloadRoots.RootListDto(defaultOnly);
            Check("roots.root_list_single_hint",
                ((List<object>)singleList["entries"]).Count == 1
                && ((string)singleList["authorizedHint"]).Contains("访问权限"));

            // 环境变量驱动的完整链路：Roots / ResolveDownloadPath / 设置 / 任务
            string oldHost = Environment.GetEnvironmentVariable(
                "GEZI_DOWNLOAD_ROOT_HOST");
            string oldAuth = Environment.GetEnvironmentVariable(
                "GEZI_AUTHORIZED_ROOTS_JSON");
            try
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", root);
                Environment.SetEnvironmentVariable(
                    "GEZI_DOWNLOAD_ROOT_HOST", "/vol1/downloads");
                Environment.SetEnvironmentVariable(
                    "GEZI_AUTHORIZED_ROOTS_JSON", authJson);
                Check("roots.env_roots_and_resolve",
                    DownloadManager.Roots.Count == 2
                    && DownloadManager.ResolveDownloadPath("@abcd1234/电影")
                        == Path.GetFullPath(Path.Combine(authRoot, "电影"))
                    && DownloadManager.ResolveDownloadPath("音乐")
                        == Path.GetFullPath(Path.Combine(root, "音乐")));

                var authSettings = new GeZiSettings
                    { DownloadSubdir = "@abcd1234/电影" };
                authSettings.ValidateAndNormalize();
                var displaySettings = new GeZiSettings
                    { DownloadSubdir = "/vol2/电影库/纪录片" };
                displaySettings.ValidateAndNormalize();
                var legacySettings = new GeZiSettings
                    { DownloadSubdir = "音乐" };
                legacySettings.ValidateAndNormalize();
                Check("roots.settings_normalize",
                    authSettings.DownloadSubdir == "@abcd1234/电影"
                    && displaySettings.DownloadSubdir == "@abcd1234/纪录片"
                    && legacySettings.DownloadSubdir == "音乐");
                Check("roots.settings_unknown_root",
                    ThrowsArg(() => new GeZiSettings
                        { DownloadSubdir = "@unknown1/电影" }
                        .ValidateAndNormalize()));
                var revokedSettings = new GeZiSettings
                    { DownloadSubdir = "@unknown1/电影" };
                revokedSettings.ValidateAndNormalize(allowUnavailableRoot: true);
                Check("roots.settings_revoked_unchanged_allowed",
                    revokedSettings.DownloadSubdir == "@unknown1/电影");
                if (linksOk)
                    Check("roots.settings_symlink_escape_rejected",
                        ThrowsArg(() => new GeZiSettings
                            { DownloadSubdir = "@abcd1234/escape" }
                            .ValidateAndNormalize()));

                // 任务路径：授权根内文件可解析且显示 NAS 路径，链接逃逸拒绝
                var authJob = new DownloadJob
                {
                    Id = "authjob", Name = "a.mkv",
                    DestDir = "@abcd1234/电影", Status = "completed",
                };
                bool jobOk = DownloadManager.TryResolveJobPath(
                    authJob, out string jobFull, out _);
                Check("roots.job_path_authorized",
                    jobOk && jobFull == Path.GetFullPath(
                        Path.Combine(authRoot, "电影", "a.mkv"))
                    && DownloadManager.ToDisplayPath(jobFull)
                        == "/vol2/电影库/电影/a.mkv");
                if (linksOk)
                {
                    var evilJob = new DownloadJob
                    {
                        Id = "eviljob", Name = "evil.mkv",
                        DestDir = "@abcd1234/电影", Status = "completed",
                    };
                    Check("roots.job_symlink_escape_rejected",
                        !DownloadManager.TryResolveJobPath(
                            evilJob, out _, out _));
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("GEZI_DOWNLOAD_ROOT", oldRoot);
                Environment.SetEnvironmentVariable(
                    "GEZI_DOWNLOAD_ROOT_HOST", oldHost);
                Environment.SetEnvironmentVariable(
                    "GEZI_AUTHORIZED_ROOTS_JSON", oldAuth);
            }
        }
    }
}
