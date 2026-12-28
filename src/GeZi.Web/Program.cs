// GeZi Web — 鸽子下载 Linux / 飞牛 fnOS 版
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Xunlei;
using GeZi.Providers.C139;
using GeZi.Providers.Pan115;
using GeZi.Providers.Tianyi;
using GeZi.Providers.PikPak;
using GeZi.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "HH:mm:ss ";
});
// ASP.NET 日志同时进 WebLog 环形缓冲（/api/logs 与诊断包，写入时脱敏）
builder.Logging.AddProvider(new WebLogLoggerProvider());

string urls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://+:8080";
builder.WebHost.UseUrls(urls);

string gatewaySocket = Environment.GetEnvironmentVariable("GATEWAY_SOCKET");
if (!string.IsNullOrWhiteSpace(gatewaySocket))
{
    builder.WebHost.ConfigureKestrel(k =>
    {
        try
        {
            string dir = Path.GetDirectoryName(gatewaySocket);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(gatewaySocket)) File.Delete(gatewaySocket);
            k.ListenUnixSocket(gatewaySocket);
            Console.WriteLine($"[GeZi] 统一网关 Unix Socket: {gatewaySocket}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GeZi] 监听 Unix Socket 失败: {ex.Message}");
        }
    });
}

builder.Services.AddSingleton<GeZiState>();
builder.Services.AddSingleton<DownloadManager>();

var app = builder.Build();

// 日志落盘：状态目录 logs/gezi-web.log（追加、2MB 轮转保留 3 份；失败不影响主流程）
WebLog.Instance.EnableFileSink(
    app.Services.GetRequiredService<GeZiState>().StateDir);
// 网盘客户端的诊断出口接到 WebLog（写入时再脱敏一层）：
// 取链失败的 code/message/HTTP 状态、重试与节流都进 /api/logs 与诊断包，
// 否则真机上只剩最终那句异常，无法定位是风控、业务拒绝还是登录失效。
QuarkClient.Diag = msg => WebLog.Instance.Debug("pan", msg);
QuarkSession.DiagSink = msg => WebLog.Instance.Debug("pan", msg);
UcDriveClient.DiagSink = msg => WebLog.Instance.Debug("pan", "UC " + msg);
WebLog.Instance.Info("startup", "GeZi Web 服务启动");

// 全局异常兜底：没被端点自己 catch 的异常统一回中文 JSON，
// 绝不把英文内部异常原文刷到前端红条；细节进日志（脱敏）。
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (Exception ex)
    {
        if (ctx.Response.HasStarted)
            throw;
        WebLog.Instance.Warn("api",
            $"未处理异常 {ctx.Request.Method} {ctx.Request.Path} "
            + ex.GetType().Name + ": " + WebLog.RedactExtra(ex.Message));
        ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(
            new { ok = false, error = ApiErrorText.Friendly(ex) }));
    }
});

string gatewayPrefix = (Environment.GetEnvironmentVariable("GATEWAY_PREFIX") ?? "").TrimEnd('/');
string webPassword = Environment.GetEnvironmentVariable("GEZI_WEB_PASSWORD") ?? "";
if (string.IsNullOrEmpty(webPassword) && string.IsNullOrWhiteSpace(gatewaySocket))
{
    // standalone 独立端口无密码：直连该端口的任何人都能操作，
    // 日志与界面都要明确警告。网关模式（GATEWAY_SOCKET 已设）时
    // Kestrel 只监听 Unix socket、不开 TCP，由飞牛网关鉴权，不警告。
    string warn = "独立端口（standalone）未设置 GEZI_WEB_PASSWORD："
        + "直连该端口无需鉴权。请在应用设置（安装向导）中设置 Web 访问密码，"
        + "或改走飞牛统一网关入口（由飞牛校验登录态）。";
    Console.Error.WriteLine("[GeZi] 警告：" + warn);
    WebLog.Instance.Warn("security", warn);
}
// 内嵌登录会话（服务端内存，过期清理）：扫码 5 分钟、迅雷短信 10 分钟
var qrSessions = new ExpiringSessionStore<QrLoginSession>();
var xunleiSmsSessions = new ExpiringSessionStore<XunleiSmsSession>();

// 入口路径恰等于网关前缀（无末尾斜杠）时必须 301 到带斜杠的地址：
// index.html / app.js 用相对路径引用 style.css、api/...，浏览器以当前
// 文档 URL 为基准解析；无斜杠时基准是 /app/，资源请求会逃出网关前缀
// 落到飞牛系统 UI（表现为打开套件却跳到飞牛自己的界面）。
// 仅对 GET/HEAD 重定向，避免改变 POST 等请求的语义。
if (!string.IsNullOrWhiteSpace(gatewayPrefix))
{
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path.Equals(gatewayPrefix, StringComparison.OrdinalIgnoreCase)
            && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)))
        {
            ctx.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            ctx.Response.Headers.Location =
                gatewayPrefix + "/" + ctx.Request.QueryString.ToString();
            return;
        }
        await next();
    });

    // 用 PathBase 剥离网关前缀，而不是在中间件里改 Request.Path：
    // 最小托管下端点路由在用户中间件之前就已按原始路径选好端点，
    // 事后改 Path 不会重新匹配，/app/gezi-downloader/api/* 会全部 404
    // （静态文件按执行时路径匹配，所以页面能开、接口全挂）。
    // UsePathBase 必须在 UseRouting 之前；显式调用 UseRouting 固定顺序。
    app.UsePathBase(gatewayPrefix);
    app.UseRouting();
}

// 独立端口鉴权：只有 Unix socket 连接才信任网关注入的 X-Trim-Userid；
// standalone TCP 连接忽略该头，设了密码必须 Basic 鉴权（防伪造头绕过）。
// 残余风险：同机能连上 socket 的进程可冒充网关，靠 socket 权限与目录隔离收口。
app.Use(async (ctx, next) =>
{
    bool trustedGateway = GatewayAuth.IsTrustedGatewayRequest(
        !string.IsNullOrEmpty(ctx.Request.Headers["X-Trim-Userid"].ToString()),
        ctx.Connection.LocalIpAddress);
    if (!trustedGateway && !string.IsNullOrEmpty(webPassword))
    {
        string auth = ctx.Request.Headers.Authorization.ToString();
        bool ok = false;
        if (auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth.Substring(6)));
                int sep = decoded.IndexOf(':');
                if (sep >= 0)
                {
                    byte[] given = Encoding.UTF8.GetBytes(decoded.Substring(sep + 1));
                    byte[] expected = Encoding.UTF8.GetBytes(webPassword);
                    ok = given.Length == expected.Length
                        && CryptographicOperations.FixedTimeEquals(given, expected);
                }
            }
            catch { }
        }
        if (!ok)
        {
            ctx.Response.StatusCode = 401;
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"GeZi Downloader\"";
            await ctx.Response.WriteAsync("需要鉴权");
            return;
        }
    }
    await next();
});

var provider = new FileExtensionContentTypeProvider();
provider.Mappings[".js"] = "application/javascript; charset=utf-8";
app.UseDefaultFiles(new DefaultFilesOptions { DefaultFileNames = { "index.html" } });
app.UseStaticFiles(new StaticFileOptions { ContentTypeProvider = provider });

string Version = "0.0.13";

app.MapGet("/api/status", (HttpContext ctx, GeZiState state, DownloadManager mgr) => Results.Ok(new
{
    name = "鸽子下载 · 飞牛版",
    version = Version,
    framework = "GeZi.Core / DownloadEngine / Providers (.NET 10, Linux)",
    // 鉴权状态：界面据此显示 standalone 无密码警告（网关入口不显示）
    viaGateway = GatewayAuth.IsTrustedGatewayRequest(
        !string.IsNullOrEmpty(ctx.Request.Headers["X-Trim-Userid"].ToString()),
        ctx.Connection.LocalIpAddress),
    webPasswordConfigured = !string.IsNullOrEmpty(webPassword),
    standaloneNoPasswordWarning = string.IsNullOrEmpty(webPassword)
        && !GatewayAuth.IsUnixSocketConnection(ctx.Connection.LocalIpAddress),
    opensslAvailable = OpenSslTls.IsAvailable,
    opensslVersion = OpenSslTls.VersionString,
    cpuCount = ConcurrencyBudget.CpuCount(),
    availableMemoryBytes = ConcurrencyBudget.AvailableMemoryBytes(),
    recommendedGlobalConcurrency = ConcurrencyBudget.GlobalFor(
        ConcurrencyBudget.AvailableMemoryBytes(), ConcurrencyBudget.CpuCount(), 0),
    downloadRoot = DownloadManager.DownloadRoot,
    accounts = state.ListAccounts().Count,
    runningTasks = mgr.CountByStatus("downloading", "queued"),
    pendingTasks = mgr.CountByStatus("pending", "paused"),
    // 0.0.11：多任务总速度/已分配连接/最新完成事件序号（前端通知轮询基线）
    totalSpeedBps = mgr.ScheduleSnapshot().totalSpeedBps,
    allocatedConnections = mgr.ScheduleSnapshot().allocatedConnections,
    lastEventSeq = mgr.LastEventSeq,
    pans = PanProviderRegistry.All.Select(k => new
    {
        kind = k.ToString(),
        name = PanUrlParser.DisplayNameOf(k),
        capabilities = PanProviderRegistry.CapabilitiesOf(k),
        credentialHint = PanProviderRegistry.CredentialHint(k),
    }),
}));

app.MapGet("/api/accounts", (GeZiState state) => Results.Ok(state.ListAccounts()));

app.MapPost("/api/accounts", async (HttpContext ctx, GeZiState state) =>
{
    var body = await JsonDocument.ParseAsync(ctx.Request.Body);
    var root = body.RootElement;
    PanKind kind = Enum.TryParse<PanKind>(GetStr(root, "kind"), true, out var parsed)
        ? parsed : throw new ArgumentException("未知网盘类型");
    string id = GetStr(root, "id");
    string label = GetStr(root, "label");
    var cred = new PanCredential
    {
        QuarkCookie = GetStr(root, "quarkCookie"),
        UcCookie = GetStr(root, "ucCookie"),
        RefreshToken = GetStr(root, "refreshToken"),
        AccessToken = GetStr(root, "accessToken"),
        AliyunDeviceId = GetStr(root, "aliyunDeviceId"),
        AliyunDevicePrivateKey = GetStr(root, "aliyunDevicePrivateKey"),
        PanToken = GetStr(root, "panToken"),
        XunleiRefreshToken = GetStr(root, "xunleiRefreshToken"),
        CaptchaToken = GetStr(root, "captchaToken"),
        DeviceId = GetStr(root, "deviceId"),
        C139Cookie = GetStr(root, "c139Cookie"),
        Pan115Cookie = GetStr(root, "pan115Cookie"),
        TianyiCookie = GetStr(root, "tianyiCookie"),
        PikPakRefreshToken = GetStr(root, "pikpakRefreshToken"),
        PikPakDeviceId = GetStr(root, "pikpakDeviceId"),
    };
    string warning = "";
    if (kind == PanKind.Xunlei && !string.IsNullOrWhiteSpace(cred.PanToken))
    {
        // 粘贴自动识别：整串 Cookie / 请求头里挑 pan_token、deviceid、captcha
        var paste = LoginPasteParser.ParseXunleiPaste(cred.PanToken);
        if (paste.HasPanToken && cred.PanToken.Trim() != paste.PanToken)
            cred.PanToken = paste.PanToken;
        if (string.IsNullOrEmpty(cred.DeviceId) && paste.DeviceId.Length > 0)
            cred.DeviceId = paste.DeviceId;
        if (string.IsNullOrEmpty(cred.CaptchaToken) && paste.CaptchaToken.Length > 0)
            cred.CaptchaToken = paste.CaptchaToken;
        if (!paste.HasPanToken)
            warning = "未从粘贴内容中识别到 pan_token，请确认复制的是登录后的 Cookie 或 Authorization 头；"
                + "也可以用短信/密码登录。";
    }
    if (kind == PanKind.Uc && !string.IsNullOrWhiteSpace(cred.UcCookie))
        warning = LoginPasteParser.CheckQuarkUcCookie(cred.UcCookie, "UC 网盘").Warning;
    if (kind == PanKind.Quark && !string.IsNullOrWhiteSpace(cred.QuarkCookie))
        warning = LoginPasteParser.CheckQuarkUcCookie(cred.QuarkCookie, "夸克网盘").Warning;
    if (kind == PanKind.Pan115 && !string.IsNullOrWhiteSpace(cred.Pan115Cookie))
    {
        var paste = Pan115LoginPaste.Parse(cred.Pan115Cookie);
        if (paste.Cookie.Length > 0) cred.Pan115Cookie = paste.Cookie;
        warning = paste.Warning;
    }
    if (kind == PanKind.Tianyi && !string.IsNullOrWhiteSpace(cred.TianyiCookie))
    {
        var paste = TianyiLoginPaste.Parse(cred.TianyiCookie);
        if (paste.Cookie.Length > 0) cred.TianyiCookie = paste.Cookie;
        warning = paste.Warning;
    }
    if (kind == PanKind.C139 && !string.IsNullOrWhiteSpace(cred.C139Cookie))
    {
        var paste = C139LoginPaste.Parse(cred.C139Cookie);
        if (paste.Cookie.Length > 0) cred.C139Cookie = paste.Cookie;
        warning = paste.Warning;
    }
    if (kind == PanKind.PikPak && !string.IsNullOrWhiteSpace(cred.PikPakRefreshToken))
    {
        var paste = PikPakPasteParser.Parse(cred.PikPakRefreshToken);
        if (paste.PackedCredential.Length > 0)
            cred.PikPakRefreshToken = paste.PackedCredential;
        if (string.IsNullOrEmpty(cred.PikPakDeviceId) && paste.DeviceId.Length > 0)
            cred.PikPakDeviceId = paste.DeviceId;
        warning = paste.Warning;
        if (string.Equals(state.GetSettings().ProxyMode, "none",
                StringComparison.OrdinalIgnoreCase))
            warning = (warning.Length > 0 ? warning + " " : "")
                + PikPakConstants.ProxyHint;
    }
    if (!cred.HasAny)
        throw new ArgumentException("请至少填写一项登录凭据");
    var rec = state.UpsertAccount(kind, id, label, cred);
    WebLog.Instance.Info("account", $"保存账号 id={rec.Id} kind={kind}");
    return Results.Ok(rec.ToPublicDto(warning));
});

app.MapDelete("/api/accounts/{id}", (string id, GeZiState state) =>
{
    bool deleted = state.DeleteAccount(id);
    if (deleted)
        WebLog.Instance.Info("account", $"删除账号 id={id}");
    return Results.Ok(new { deleted });
});

app.MapPost("/api/share/parse", async (HttpContext ctx, GeZiState state, DownloadManager mgr) =>
{
    var body = await JsonDocument.ParseAsync(ctx.Request.Body);
    string text = GetStr(body.RootElement, "text");
    string passcode = GetStr(body.RootElement, "passcode");
    string accountId = GetStr(body.RootElement, "accountId");
    var account = state.FindAccount(accountId);
    // recursive 缺省 true（递归展开子文件夹）；显式 false 时保持旧单层行为
    bool recursive = !body.RootElement.TryGetProperty("recursive", out var r)
        || r.ValueKind != JsonValueKind.False;
    return Results.Ok(await mgr.ParseShareAsync(text, passcode, account, recursive));
});

app.MapPost("/api/download", async (HttpContext ctx, GeZiState state, DownloadManager mgr) =>
{
    var body = await JsonDocument.ParseAsync(ctx.Request.Body);
    var root = body.RootElement;
    string accountId = GetStr(root, "accountId");
    var account = state.FindAccount(accountId)
        ?? throw new InvalidOperationException("请先选择已登录账号");

    if (!root.TryGetProperty("share", out var share)
        || share.ValueKind != JsonValueKind.Object)
        throw new ArgumentException("缺少分享信息，请重新解析分享链接");
    var shareRef = new PanShareRef
    {
        Kind = Enum.TryParse<PanKind>(GetStr(share, "kind"), true, out var k) ? k : PanKind.Quark,
        ShareId = GetStr(share, "shareId"),
        Passcode = GetStr(share, "passcode"),
        StartFid = string.IsNullOrEmpty(GetStr(share, "startFid")) ? "0" : GetStr(share, "startFid"),
        RawUrl = GetStr(share, "rawUrl"),
    };

    var files = new List<PanFileEntry>();
    if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
    {
        foreach (var f in filesEl.EnumerateArray())
        {
            files.Add(new PanFileEntry
            {
                Fid = GetStr(f, "fid"),
                Name = GetStr(f, "name"),
                Size = JsonSafe.GetInt64(f, "size"),
                Token = GetStr(f, "token"),
                Md5 = GetStr(f, "md5"),
                RelativePath = GetStr(f, "relativePath"),
            });
        }
    }

    string dir = GetStr(root, "destDir");
    int? chunks = null;
    int chunkCountValue = JsonSafe.GetInt32(root, "chunkCount", 0);
    if (chunkCountValue > 0)
        chunks = chunkCountValue;

    return Results.Ok(await mgr.StartDownloadsAsync(shareRef, files, account, dir, chunks));
});

// 任务列表：keyword=文件名包含、status=逗号分隔多状态（均可选，0.0.11）
app.MapGet("/api/tasks", (HttpContext ctx, DownloadManager mgr) =>
    Results.Ok(mgr.ListJobs(
        ctx.Request.Query["keyword"].ToString(),
        ctx.Request.Query["status"].ToString())));
// 批量操作：{action: pause|resume|delete|retry, ids:[...]} 逐条报告
app.MapPost("/api/tasks/batch", async (HttpContext ctx, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        var ids = new List<string>();
        if (root.TryGetProperty("ids", out var idsEl)
            && idsEl.ValueKind == JsonValueKind.Array)
            foreach (var el in idsEl.EnumerateArray())
                if (el.ValueKind == JsonValueKind.String)
                    ids.Add(el.GetString());
        var results = await mgr.BatchOperateAsync(GetStr(root, "action"), ids);
        return Results.Ok(new
        {
            ok = true,
            succeeded = results.Count(r => r.Ok),
            failed = results.Count(r => !r.Ok),
            results = results.Select(r => r.ToDto()).ToList(),
        });
    }
    catch (Exception ex) { return ApiError(ex); }
});
// 重试全部失败任务
app.MapPost("/api/tasks/retry-failed", async (DownloadManager mgr) =>
{
    var results = await mgr.RetryAllFailedAsync();
    return Results.Ok(new
    {
        ok = true,
        total = results.Count,
        started = results.Count(r => r.Ok),
        failed = results.Count(r => !r.Ok),
        results = results.Select(r => r.ToDto()).ToList(),
    });
});
// 任务终态事件增量轮询（完成通知）：after=上次 lastSeq，limit<=200
app.MapGet("/api/tasks/events", (HttpContext ctx, DownloadManager mgr) =>
{
    long after = long.TryParse(ctx.Request.Query["after"].ToString(), out var a) ? a : 0;
    int limit = int.TryParse(ctx.Request.Query["limit"].ToString(), out var l) && l > 0
        ? l : 100;
    var (events, lastSeq) = mgr.ListEvents(after, limit);
    return Results.Ok(new { events, lastSeq });
});
app.MapPost("/api/tasks/{id}/pause", (string id, DownloadManager mgr) =>
    Results.Ok(new { ok = mgr.Pause(id) }));
app.MapPost("/api/tasks/{id}/resume", async (string id, DownloadManager mgr) =>
{
    var (ok, error) = await mgr.ResumeJobAsync(id);
    return ok ? Results.Ok(new { ok = true })
        : Results.BadRequest(new { ok = false, error });
});
app.MapPost("/api/tasks/{id}/cancel", (string id, DownloadManager mgr) =>
    Results.Ok(new { ok = mgr.Cancel(id) }));
app.MapDelete("/api/tasks/{id}", (string id, DownloadManager mgr) =>
    Results.Ok(new { ok = mgr.DeleteJob(id) }));
app.MapPost("/api/tasks/clear-finished", (DownloadManager mgr) =>
    Results.Ok(new { ok = true, deleted = mgr.ClearFinished() }));
app.MapPost("/api/tasks/resume-pending", async (DownloadManager mgr) =>
    Results.Ok(new { ok = true, started = await mgr.ResumePendingAsync() }));

// ── 任务文件在线预览（Range 流式，仅下载根目录内） ──
app.MapGet("/api/tasks/{id}/preview", (string id, DownloadManager mgr) =>
{
    var job = mgr.GetJob(id);
    if (job == null)
        return Results.NotFound(new { ok = false, error = "任务不存在" });
    if (!DownloadManager.IsPreviewableVideo(job.Name))
        return Results.BadRequest(new { ok = false, error = "该文件不是浏览器可预览的视频格式" });
    if (!DownloadManager.TryResolveJobPath(job, out string fullPath, out string error))
        return Results.BadRequest(new { ok = false, error });
    if (!File.Exists(fullPath))
        return Results.NotFound(new { ok = false, error = "目标文件已不存在，无法预览" });
    // enableRangeProcessing: ASP.NET Core 处理 Range/If-Range，回 206 Partial Content
    var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
        FileShare.ReadWrite, bufferSize: 128 * 1024, useAsync: true);
    return Results.File(stream, DownloadManager.PreviewContentType(job.Name),
        enableRangeProcessing: true);
});

// ── 检查更新（GitHub Releases，rrall1985/GeZi-downloader-fnos） ──
app.MapGet("/api/update/check", async (GeZiState state, DownloadManager mgr) =>
{
    // 确保设置里的代理已注入 NetworkOptions（检查更新与下载同走显式代理）
    try { state.GetSettings().ApplyToRuntime(); } catch { }
    var checker = new GeZi.Services.GitHubReleaseChecker("rrall1985", "GeZi-downloader-fnos",
        TimeSpan.FromSeconds(10));
    var (release, error) = await checker.FindLatestWithErrorAsync();
    if (release == null)
    {
        WebLog.Instance.Warn("update", "检查更新失败：" + error);
        return Results.Ok(new
        {
            ok = false,
            currentVersion = Version,
            latestVersion = "",
            hasUpdate = false,
            releaseUrl = checker.ReleasesPageUrl,
            error,
            message = error,
        });
    }
    GeZi.Services.UpdateVersion.TryParse(Version, out var current);
    bool hasUpdate = current == null || release.Version.CompareTo(current) > 0;
    string latest = release.Version.ToString();
    string message = hasUpdate
        ? $"发现新版本 v{latest}（当前 v{Version}），可前往发行版页面下载 fpk 升级"
        : $"已是最新版本 v{Version}";
    WebLog.Instance.Info("update",
        $"检查更新完成 current={Version} latest={latest} hasUpdate={hasUpdate}");
    return Results.Ok(new
    {
        ok = true,
        currentVersion = Version,
        latestVersion = latest,
        hasUpdate,
        releaseUrl = release.HtmlUrl,
        releaseName = release.Title ?? "",
        publishedAt = release.PublishedAt?.ToString("yyyy-MM-dd") ?? "",
        assetName = release.AssetName ?? "",
        assetUrl = release.AssetUrl ?? "",
        error = "",
        message,
    });
});

// ── 设置页 ──
app.MapGet("/api/settings", (GeZiState state) => Results.Ok(state.GetSettings().ToDto()));
app.MapPut("/api/settings", async (HttpContext ctx, GeZiState state, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        var cur = state.GetSettings();
        var next = new GeZiSettings
        {
            DownloadSubdir = GetStr(root, "downloadSubdir"),
            MaxBytesPerSecond = GetLong(root, "maxBytesPerSecond"),
            MaxConcurrentTasks = GetInt(root, "maxConcurrentTasks", cur.MaxConcurrentTasks),
            DefaultChunkCount = GetInt(root, "defaultChunkCount", 0),
            GlobalConcurrency = GetInt(root, "globalConcurrency", 0),
            QuarkConcurrency = GetInt(root, "quarkConcurrency", cur.QuarkConcurrency),
            UcConcurrency = GetInt(root, "ucConcurrency", cur.UcConcurrency),
            AliyunConcurrency = GetInt(root, "aliyunConcurrency", cur.AliyunConcurrency),
            XunleiConcurrency = GetInt(root, "xunleiConcurrency", cur.XunleiConcurrency),
            C139Concurrency = GetInt(root, "c139Concurrency", cur.C139Concurrency),
            Pan115Concurrency = GetInt(root, "pan115Concurrency", cur.Pan115Concurrency),
            TianyiConcurrency = GetInt(root, "tianyiConcurrency", cur.TianyiConcurrency),
            PikPakConcurrency = GetInt(root, "pikpakConcurrency", cur.PikPakConcurrency),
            ProxyMode = GetStr(root, "proxyMode"),
            ProxyHost = GetStr(root, "proxyHost"),
            ProxyPort = GetInt(root, "proxyPort", 0),
            ProxyUsername = GetStr(root, "proxyUsername"),
            AutoResume = GetBool(root, "autoResume"),
            CompletionNotify = GetStr(root, "completionNotify"),
            HistoryLimit = GetInt(root, "historyLimit", cur.HistoryLimit),
            // 缺省保持现值（旧前端不带此字段时不误关已开启的哈希校验）
            VerifyHashOnComplete = root.TryGetProperty("verifyHashOnComplete", out _)
                ? GetBool(root, "verifyHashOnComplete")
                : cur.VerifyHashOnComplete,
        };
        // proxyPassword：缺省/空 = 保持原密码；clearProxyPassword=true = 清除
        string proxyPassword = null;
        if (GetBool(root, "clearProxyPassword")) proxyPassword = "";
        else if (!string.IsNullOrEmpty(GetStr(root, "proxyPassword")))
            proxyPassword = GetStr(root, "proxyPassword");
        var saved = state.UpdateSettings(next, proxyPassword);
        mgr.ApplySettings();
        WebLog.Instance.Info("settings", "设置已保存");
        return Results.Ok(saved.ToDto());
    }
    catch (ArgumentException ex)
    {
        return Results.BadRequest(new { ok = false, error = ex.Message });
    }
});


// ── 设置备份/导入导出（0.0.11） ──
// 导出：{password} → 加密包文件下载（设置+账号凭据+任务记录，
// AES-GCM+PBKDF2，文件内无明文凭据；口令不落盘不进日志）。
app.MapPost("/api/settings/export", async (HttpContext ctx, GeZiState state) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        string password = GetStr(body.RootElement, "password");
        string envelope = SettingsBackup.Encrypt(
            state.BuildBackupPayload(Version), password);
        password = "";
        WebLog.Instance.Info("settings", "已导出加密备份包");
        string fileName = "gezi-backup-"
            + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".gezibak";
        return Results.File(Encoding.UTF8.GetBytes(envelope),
            "application/json; charset=utf-8", fileName);
    }
    catch (Exception ex) { return ApiError(ex); }
});

// 导入：{password, content: 备份文件文本, mergeStrategy: overwrite|skip,
// applySettings: bool（缺省 true）} → 合并计数。账号同 id 按策略
// 覆盖/跳过，任务同 id 一律跳过；导入的待续传任务立即可见可续传。
app.MapPost("/api/settings/import", async (
    HttpContext ctx, GeZiState state, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        string password = GetStr(root, "password");
        string payload = SettingsBackup.Decrypt(GetStr(root, "content"), password);
        password = "";
        bool applySettings = !root.TryGetProperty("applySettings", out var asEl)
            || asEl.ValueKind != JsonValueKind.False;
        var result = state.ImportBackupPayload(
            payload, GetStr(root, "mergeStrategy"), applySettings);
        payload = "";
        int jobsVisible = mgr.ReloadJobsFromState();
        mgr.ApplySettings();
        WebLog.Instance.Info("settings",
            $"导入备份完成 accountsAdded={result.AccountsAdded} "
            + $"overwritten={result.AccountsOverwritten} skipped={result.AccountsSkipped} "
            + $"jobsAdded={result.JobsAdded} jobsSkipped={result.JobsSkipped} "
            + $"settingsApplied={result.SettingsApplied}");
        return Results.Ok(new
        {
            ok = true,
            accountsAdded = result.AccountsAdded,
            accountsOverwritten = result.AccountsOverwritten,
            accountsSkipped = result.AccountsSkipped,
            jobsAdded = result.JobsAdded,
            jobsSkipped = result.JobsSkipped,
            jobsVisible,
            settingsApplied = result.SettingsApplied,
            warning = result.Warning,
        });
    }
    catch (Exception ex) { return ApiError(ex); }
});

// ── 设置页保存目录浏览/新建（多根，锁在所选根内） ──
// root = 根 id（缺省 default；授权根 id 见 DownloadRoots），
// path = 该根内相对子路径（空 = 根目录）；root 缺省时 path 也可直接
// 传存储格式 "@<rootId>/相对" 或 NAS 显示路径。返回一级子目录、面包屑、上级、宿主
// 视图路径、roots 列表与当前根信息；无授权根时 authorizedHint 给引导。
// root=__roots 返回根目录列表视图（选择器根层「返回上一层」到达，0.0.8）。
// strict=1 为地址栏口径：path 按 NAS 完整路径/相对子目录严格解析
// （current = 当前所在根 id，相对路径按它解释），未授权/不存在中文报错，
// 不做旧兼容的剥前导 '/' 回退。
app.MapGet("/api/settings/browse", (HttpContext ctx) =>
{
    try
    {
        var roots = DownloadManager.Roots;
        string rootId = ctx.Request.Query["root"].ToString().Trim();
        string path = ctx.Request.Query["path"].ToString();
        if (rootId == DownloadRoots.RootListId)
            return Results.Ok(DownloadRoots.RootListDto(roots));
        bool strict = ctx.Request.Query["strict"].ToString() == "1";
        if (strict)
        {
            string current = ctx.Request.Query["current"].ToString().Trim();
            (rootId, path) = DownloadRoots.ResolveAddressInput(
                path, roots, current.Length == 0 ? null : current);
        }
        else if (rootId.Length == 0)
            (rootId, path) = DownloadRoots.NormalizeInput(path, roots);
        var root = DownloadRoots.Find(roots, rootId)
            ?? throw DownloadRoots.RootUnavailable(rootId);
        if (strict)
        {
            string full = DownloadDirBrowser.ResolveUnderRoot(
                root.ContainerPath, path);
            if (!Directory.Exists(full))
                throw new ArgumentException("目录不存在："
                    + DownloadDirBrowser.DisplayPath(root.DisplayPath, path)
                    + "（请确认路径无误，或先在当前目录新建文件夹）");
        }
        var dto = DownloadDirBrowser.Browse(
            root.ContainerPath, root.DisplayPath, path,
            root.IsDefault ? "下载目录" : root.Label);
        DownloadRoots.AddRootFields(dto, roots, root,
            DownloadDirBrowser.NormalizeRelative(path));
        return Results.Ok(dto);
    }
    catch (Exception ex) { return ApiError(ex); }
});

app.MapPost("/api/settings/mkdir", async (HttpContext ctx) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var rootEl = body.RootElement;
        var roots = DownloadManager.Roots;
        string rootId = GetStr(rootEl, "root").Trim();
        string path = GetStr(rootEl, "path");
        if (rootId.Length == 0)
            (rootId, path) = DownloadRoots.NormalizeInput(path, roots);
        var root = DownloadRoots.Find(roots, rootId)
            ?? throw DownloadRoots.RootUnavailable(rootId);
        var created = DownloadDirBrowser.CreateFolder(
            root.ContainerPath, root.DisplayPath,
            path, GetStr(rootEl, "name"));
        DownloadRoots.AddRootFields(created, roots, root,
            (string)created["path"]);
        WebLog.Instance.Info("settings", "已新建保存子目录");
        return Results.Ok(created);
    }
    catch (Exception ex) { return ApiError(ex); }
});

// ── 我的网盘 ──
app.MapPost("/api/drive/list", async (HttpContext ctx, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        return Results.Ok(await mgr.ListOwnDirAsync(
            GetStr(root, "accountId"), GetStr(root, "parentId"), GetStr(root, "keyword")));
    }
    catch (Exception ex) { return ApiError(ex); }
});

app.MapPost("/api/drive/expand", async (HttpContext ctx, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        return Results.Ok(await mgr.ExpandOwnAsync(
            GetStr(root, "accountId"), ParseEntries(root, "entries")));
    }
    catch (Exception ex) { return ApiError(ex); }
});

app.MapPost("/api/drive/download", async (HttpContext ctx, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        var account = mgr.RequireAccount(GetStr(root, "accountId"));
        int? chunks = null;
        int chunkCountValue = JsonSafe.GetInt32(root, "chunkCount", 0);
        if (chunkCountValue > 0)
            chunks = chunkCountValue;
        return Results.Ok(await mgr.StartOwnDownloadsAsync(
            ParseEntries(root, "files"), account, GetStr(root, "destDir"), chunks));
    }
    catch (Exception ex) { return ApiError(ex); }
});

// ── 直链与导出 ──
app.MapPost("/api/links", async (HttpContext ctx, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        PanShareRef shareRef = null;
        if (root.TryGetProperty("share", out var shareEl)
            && shareEl.ValueKind == JsonValueKind.Object)
            shareRef = ParseShareRefEl(shareEl);
        return Results.Ok(await mgr.GetLinksAsync(
            GetStr(root, "accountId"), GetStr(root, "source"), shareRef,
            ParseEntries(root, "files")));
    }
    catch (Exception ex) { return ApiError(ex); }
});

app.MapPost("/api/links/export", async (HttpContext ctx) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        string format = GetStr(root, "format");
        var items = new List<LinkExportItem>();
        if (root.TryGetProperty("items", out var itemsEl)
            && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var it in itemsEl.EnumerateArray())
            {
                items.Add(new LinkExportItem
                {
                    Name = GetStr(it, "name"),
                    Size = JsonSafe.GetInt64(it, "size"),
                    RelativePath = GetStr(it, "relativePath"),
                    Url = GetStr(it, "url"),
                });
            }
        }
        // 纯函数生成；绝不包含账号 Cookie/token（入参本身也没有）
        string text = LinkExportText.Build(format, items);
        WebLog.Instance.Info("links",
            $"导出直链 format={format} items={items.Count}");
        return Results.File(Encoding.UTF8.GetBytes(text),
            "text/plain; charset=utf-8", LinkExportText.FileNameFor(format));
    }
    catch (Exception ex) { return ApiError(ex); }
});

// ── 批量导入 ──
// 粘贴即识别：只拆分不发网络请求，不回传提取码明文
app.MapPost("/api/share/split", async (HttpContext ctx) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var refs = ShareTextSplitter.Split(GetStr(body.RootElement, "text"));
        return Results.Ok(new
        {
            count = refs.Count,
            items = refs.Select(r => new
            {
                kind = r.Kind.ToString(),
                kindName = PanUrlParser.DisplayNameOf(r.Kind),
                shareId = r.ShareId,
                hasPasscode = r.HasPasscode,
            }).ToList(),
        });
    }
    catch (Exception ex) { return ApiError(ex); }
});

app.MapPost("/api/share/parse-batch", async (HttpContext ctx, DownloadManager mgr) =>
{
    try
    {
        var body = await JsonDocument.ParseAsync(ctx.Request.Body);
        var root = body.RootElement;
        return Results.Ok(await mgr.ParseShareBatchAsync(
            GetStr(root, "text"), GetStr(root, "accountId")));
    }
    catch (Exception ex) { return ApiError(ex); }
});

// ── 日志与诊断包 ──
// level 过滤语义：该级别及以上（如 warn = warn+error）；after=seq 增量拉取
app.MapGet("/api/logs", (HttpContext ctx) =>
{
    long after = long.TryParse(ctx.Request.Query["after"].ToString(), out var a) ? a : 0;
    int limit = int.TryParse(ctx.Request.Query["limit"].ToString(), out var l) && l > 0
        ? l : 500;
    string level = ctx.Request.Query["level"].ToString();
    var (entries, lastSeq, total) = WebLog.Instance.Query(after, level, limit);
    return Results.Ok(new
    {
        entries = entries.Select(e => e.ToDto()).ToList(),
        lastSeq,
        total,
    });
});

app.MapPost("/api/logs/clear", () =>
{
    WebLog.Instance.Clear();
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/diagnostics", (GeZiState state, DownloadManager mgr) =>
    Results.File(DiagnosticsPack.Build(Version, state, mgr),
        "application/zip", "gezi-diagnostics.zip"));

// ── 内嵌登录：夸克/UC/阿里扫码（统一会话）+ 迅雷短信/密码 ──
// 凭据只加密落盘、不进日志；会话只在服务端内存，过期清理。
app.MapPost("/api/qr/start", async (HttpContext ctx) =>
{
    var body = await ReadJsonBodyAsync(ctx);
    string kindText = body.HasValue ? GetStr(body.Value, "kind") : "";
    PanKind kind = PanKind.Quark;
    if (!string.IsNullOrWhiteSpace(kindText)
        && !Enum.TryParse<PanKind>(kindText, true, out kind))
        return Results.BadRequest(new { ok = false, error = "未知网盘类型：" + kindText });
    if (kind == PanKind.Xunlei)
        return Results.BadRequest(new
        {
            ok = false,
            error = "迅雷不支持扫码登录，请用手机号短信或账号密码登录",
        });
    if (kind is PanKind.C139 or PanKind.Pan115 or PanKind.Tianyi)
        return Results.BadRequest(new
        {
            ok = false,
            error = PanUrlParser.DisplayNameOf(kind)
                + "不支持扫码登录，请在浏览器登录后粘贴 Cookie 登录",
        });
    if (kind == PanKind.PikPak)
        return Results.BadRequest(new
        {
            ok = false,
            error = "PikPak 不支持扫码登录，请用账号密码或粘贴 refresh_token 登录",
        });

    string sessionId = Guid.NewGuid().ToString("N");
    if (kind == PanKind.Aliyun)
    {
        var svc = new AliyunQrLoginService();
        var qr = await svc.GenerateAsync();
        if (!qr.Ok)
        {
            svc.Dispose();
            return Results.BadRequest(new { ok = false, error = qr.Error });
        }
        qrSessions.Put(sessionId, new QrLoginSession
        {
            Kind = kind, AliyunService = svc, AliyunT = qr.T, AliyunCk = qr.Ck,
        }, TimeSpan.FromMinutes(5));
        return Results.Ok(new { ok = true, kind = kind.ToString(), token = sessionId, qrUrl = qr.CodeContent });
    }

    var cas = new LoginQrService(kind);
    var (ok, token, qrUrl, error) = await cas.GetQrCodeAsync();
    if (!ok)
    {
        cas.Dispose();
        return Results.BadRequest(new { ok = false, error });
    }
    qrSessions.Put(sessionId, new QrLoginSession
    {
        Kind = kind, CasService = cas, CasToken = token,
    }, TimeSpan.FromMinutes(5));
    return Results.Ok(new { ok = true, kind = kind.ToString(), token = sessionId, qrUrl });
});

app.MapPost("/api/qr/poll", async (HttpContext ctx, GeZiState state) =>
{
    var body = await ReadJsonBodyAsync(ctx);
    string token = body.HasValue ? GetStr(body.Value, "token") : "";
    if (string.IsNullOrWhiteSpace(token))
        return Results.BadRequest(new { ok = false, error = "缺少扫码会话 token，请重新获取二维码" });
    if (!qrSessions.TryGet(token, out var session))
        return Results.BadRequest(new
        {
            ok = false, stage = "Expired",
            error = "二维码会话已失效，请重新获取二维码",
        });
    if (Interlocked.Exchange(ref session.Polling, 1) == 1)
        return Results.Ok(new { ok = true, stage = "WaitingScan", message = "正在确认登录状态…" });
    try
    {
        if (session.Kind == PanKind.Aliyun)
        {
            var poll = await session.AliyunService.PollOnceAsync(session.AliyunT, session.AliyunCk);
            switch (poll.Stage)
            {
                case AliyunQrStage.Expired:
                    qrSessions.Remove(token);
                    return Results.Ok(new
                    {
                        ok = true, stage = "Expired",
                        error = string.IsNullOrEmpty(poll.Message)
                            ? "二维码已过期，请刷新重试" : poll.Message,
                    });
                case AliyunQrStage.Confirmed:
                {
                    qrSessions.Remove(token);
                    // refresh_token 优先保存；校验时只带 refresh 触发轮换+设备会话注册，
                    // 失败再用 access_token 兜底校验（见 LoginFlow）。
                    var cred = new PanCredential
                    {
                        RefreshToken = poll.RefreshToken,
                        AccessToken = poll.AccessToken,
                    };
                    var validateCred = !string.IsNullOrEmpty(poll.RefreshToken)
                        ? new PanCredential { RefreshToken = poll.RefreshToken } : cred;
                    var fallback = !string.IsNullOrEmpty(poll.RefreshToken)
                        && !string.IsNullOrEmpty(poll.AccessToken)
                        ? new PanCredential { AccessToken = poll.AccessToken } : null;
                    var saved = await LoginFlow.SaveAndValidateAsync(state, PanKind.Aliyun,
                        "阿里云盘（扫码登录）", cred, validateCred, fallback);
                    return Results.Ok(LoginResultDto(saved, "阿里云盘扫码登录成功"));
                }
                case AliyunQrStage.ScannedWaitConfirm:
                    return Results.Ok(new { ok = true, stage = "ScannedWaitConfirm", message = poll.Message });
                default:
                    return Results.Ok(new { ok = true, stage = "WaitingScan", message = poll.Message });
            }
        }

        // 夸克 / UC：CAS 单次轮询
        var casPoll = await session.CasService.PollOnceAsync(session.CasToken);
        if (casPoll.Stage == QrLoginStage.GotTicket && !string.IsNullOrEmpty(casPoll.Ticket))
        {
            var (ok, cookie, error) = await session.CasService.ExchangeTicketAsync(casPoll.Ticket);
            qrSessions.Remove(token);
            if (!ok || string.IsNullOrEmpty(cookie))
                return Results.Ok(new { ok = false, stage = "GotTicket", loggedIn = false, error });
            var cred = session.Kind == PanKind.Uc
                ? new PanCredential { UcCookie = cookie }
                : new PanCredential { QuarkCookie = cookie };
            string label = session.Kind == PanKind.Uc ? "UC 网盘（扫码登录）" : "夸克网盘（扫码登录）";
            var saved = await LoginFlow.SaveAndValidateAsync(state, session.Kind, label, cred);
            // error 在 UC 缺 __pus 时是警告文案，校验通过也要带给前端提示
            return Results.Ok(LoginResultDto(saved,
                PanUrlParser.DisplayNameOf(session.Kind) + "扫码登录成功", error));
        }
        if (casPoll.Stage == QrLoginStage.Expired)
        {
            qrSessions.Remove(token);
            return Results.Ok(new
            {
                ok = true, stage = "Expired",
                error = "二维码已过期，请刷新重试",
                message = casPoll.Message,
            });
        }
        return Results.Ok(new
        {
            ok = true, stage = casPoll.Stage.ToString(), message = casPoll.Message,
        });
    }
    finally
    {
        Interlocked.Exchange(ref session.Polling, 0);
    }
});

// 迅雷短信登录第一步：发验证码（会话在服务端内存，10 分钟过期）
app.MapPost("/api/login/xunlei/sms/send", async (HttpContext ctx, GeZiState state) =>
{
    var body = await ReadJsonBodyAsync(ctx);
    string mobile = body.HasValue ? GetStr(body.Value, "mobile") : "";
    if (!XunleiLoginService.IsMobile(mobile))
        return Results.BadRequest(new { ok = false, error = "请输入正确的手机号（11 位，1 开头）" });

    var svc = new XunleiLoginService(LoginFlow.ExistingDeviceId(state, PanKind.Xunlei));
    try
    {
        bool sent = await svc.SendSmsAsync(mobile);
        if (!sent)
        {
            string err = svc.LastError;
            svc.Dispose();
            return Results.Ok(new { ok = false, error = err });
        }
    }
    catch (XunleiVerificationRequiredException ex)
    {
        svc.Dispose();
        return Results.Ok(new { ok = false, verificationRequired = true, error = ex.Message });
    }
    catch (Exception ex)
    {
        svc.Dispose();
        return Results.Ok(new { ok = false, error = WebLog.RedactExtra(ex.Message) });
    }

    string sessionId = Guid.NewGuid().ToString("N");
    string digits = XunleiLoginService.NormalizeMobile(mobile);
    xunleiSmsSessions.Put(sessionId, new XunleiSmsSession
    {
        Service = svc,
        MobileMasked = digits.Substring(0, 3) + "****" + digits.Substring(7),
    }, TimeSpan.FromMinutes(10));
    WebLog.Instance.Info("account", "迅雷短信验证码已发送");
    return Results.Ok(new
    {
        ok = true, sessionId,
        message = "验证码已发送，请在 10 分钟内输入",
    });
});

// 迅雷短信登录第二步：验证码换令牌，保存 pan_token + refresh_token + 设备 ID 并校验
app.MapPost("/api/login/xunlei/sms/verify", async (HttpContext ctx, GeZiState state) =>
{
    var body = await ReadJsonBodyAsync(ctx);
    string sessionId = body.HasValue ? GetStr(body.Value, "sessionId") : "";
    string code = body.HasValue ? GetStr(body.Value, "code") : "";
    if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(code))
        return Results.BadRequest(new { ok = false, error = "缺少会话或验证码，请重新发送验证码" });
    if (!xunleiSmsSessions.TryGet(sessionId, out var session))
        return Results.BadRequest(new
        {
            ok = false, error = "验证会话已失效，请重新发送验证码",
        });

    XunleiLoginResult login;
    try
    {
        login = await session.Service.VerifySmsAsync(code);
    }
    catch (XunleiVerificationRequiredException ex)
    {
        xunleiSmsSessions.Remove(sessionId);
        return Results.Ok(new { ok = false, verificationRequired = true, error = ex.Message });
    }
    catch (Exception ex)
    {
        return Results.Ok(new { ok = false, error = WebLog.RedactExtra(ex.Message) });
    }
    if (login == null || !login.Ok)
        return Results.Ok(new { ok = false, error = session.Service.LastError });

    string deviceId = session.Service.DeviceId;
    xunleiSmsSessions.Remove(sessionId);
    var saved = await LoginFlow.SaveAndValidateAsync(state, PanKind.Xunlei,
        "迅雷云盘（短信登录）", new PanCredential
        {
            PanToken = login.AccessToken,
            XunleiRefreshToken = login.RefreshToken,
            DeviceId = deviceId,
        });
    return Results.Ok(LoginResultDto(saved, "迅雷云盘登录成功"));
});

// 迅雷账号密码登录：密码只透传给迅雷登录接口，不落盘、不进日志
app.MapPost("/api/login/xunlei/password", async (HttpContext ctx, GeZiState state) =>
{
    var body = await ReadJsonBodyAsync(ctx);
    string account = body.HasValue ? GetStr(body.Value, "account") : "";
    string password = body.HasValue ? GetStr(body.Value, "password") : "";
    if (string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password))
        return Results.BadRequest(new { ok = false, error = "请输入迅雷账号和密码" });

    using var svc = new XunleiLoginService(LoginFlow.ExistingDeviceId(state, PanKind.Xunlei));
    XunleiLoginResult login;
    try
    {
        login = await svc.PasswordAsync(account.Trim(), password);
    }
    catch (XunleiVerificationRequiredException ex)
    {
        return Results.Ok(new { ok = false, verificationRequired = true, error = ex.Message });
    }
    catch (Exception ex)
    {
        return Results.Ok(new { ok = false, error = WebLog.RedactExtra(ex.Message) });
    }
    finally
    {
        password = "";
    }
    if (login == null || !login.Ok)
        return Results.Ok(new { ok = false, error = svc.LastError });

    var saved = await LoginFlow.SaveAndValidateAsync(state, PanKind.Xunlei,
        "迅雷云盘（账号登录）", new PanCredential
        {
            PanToken = login.AccessToken,
            XunleiRefreshToken = login.RefreshToken,
            DeviceId = svc.DeviceId,
        });
    return Results.Ok(LoginResultDto(saved, "迅雷云盘登录成功"));
});

// PikPak 账号密码登录（纯协议）：密码只用于本次登录不保存；
// 设备指纹复用已有账号的，没有则生成后随凭据落盘永久复用。
// 境外服务：代理为 none 时先提示（不拦截，用户可能有透明代理）。
app.MapPost("/api/login/pikpak/password", async (HttpContext ctx, GeZiState state) =>
{
    var body = await ReadJsonBodyAsync(ctx);
    string account = body.HasValue ? GetStr(body.Value, "account") : "";
    string password = body.HasValue ? GetStr(body.Value, "password") : "";
    if (string.IsNullOrWhiteSpace(account) || string.IsNullOrEmpty(password))
        return Results.BadRequest(new { ok = false, error = "请输入 PikPak 账号和密码" });

    string deviceId = LoginFlow.ExistingPikPakDeviceId(state)
        ?? PikPakProtocol.NewDeviceId();
    string refreshToken;
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        (refreshToken, _) = await PikPakClient.LoginAsync(
            account.Trim(), password, deviceId, cts.Token);
    }
    catch (Exception ex)
    {
        string error = WebLog.RedactExtra(ex.Message);
        if (string.Equals(state.GetSettings().ProxyMode, "none",
                StringComparison.OrdinalIgnoreCase))
            error += "。" + PikPakConstants.ProxyHint;
        return Results.Ok(new { ok = false, error });
    }
    finally
    {
        password = "";
    }
    var saved = await LoginFlow.SaveAndValidateAsync(state, PanKind.PikPak,
        "PikPak（账号登录）", new PanCredential
        {
            PikPakRefreshToken = "pprt:" + refreshToken,
            PikPakDeviceId = deviceId,
        });
    return Results.Ok(LoginResultDto(saved, "PikPak 登录成功"));
});

app.MapGet("/api/qr/image", async (HttpContext ctx) =>
{
    string url = ctx.Request.Query["url"].ToString();
    if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest();
    // 二维码由前端渲染，这里只提供图标占位
    return Results.Redirect(url);
});

app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

// Socket 文件在服务器启动绑定时才创建，必须在启动完成后再设置权限，
// 否则 chmod 会因文件不存在而静默失败（曾导致 Socket 权限停留在 755）。
// 默认 666：真机网关 nginx www-data 与 socket 属主不同组，660 会 502。
// 对齐属组（compose group_add + GEZI_GATEWAY_SOCKET_GID）后可设 660 收紧。
// chmod/chgrp 失败不阻断启动，只记日志。
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (string.IsNullOrWhiteSpace(gatewaySocket)) return;
    if (OperatingSystem.IsWindows()) return;
    try
    {
        string modeText = Environment.GetEnvironmentVariable("GEZI_GATEWAY_SOCKET_MODE");
        if (!GatewayAuth.TryParseSocketMode(modeText, out var mode))
        {
            Console.Error.WriteLine(
                $"[GeZi] GEZI_GATEWAY_SOCKET_MODE 值不合法（{modeText}），回退 666");
            WebLog.Instance.Warn("security",
                "GEZI_GATEWAY_SOCKET_MODE 值不合法，已回退 666");
        }
        if (!GatewayAuth.TryChgrpSocket(gatewaySocket,
                Environment.GetEnvironmentVariable("GEZI_GATEWAY_SOCKET_GID"),
                out string chgrpError))
        {
            Console.Error.WriteLine($"[GeZi] Socket chgrp 失败（不阻断启动）: {chgrpError}");
            WebLog.Instance.Warn("security", "Socket chgrp 失败：" + chgrpError);
        }
        File.SetUnixFileMode(gatewaySocket, mode);
        string modeOctal = Convert.ToString((int)mode, 8).PadLeft(3, '0');
        Console.WriteLine($"[GeZi] Socket 权限已设为 {modeOctal}: {gatewaySocket}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[GeZi] 设置 Socket 权限失败（不阻断启动）: {ex.Message}");
        WebLog.Instance.Warn("security", "设置 Socket 权限失败：" + ex.Message);
    }
});

// 重启自动续传（设置开启时）：后台启动，不阻塞服务就绪
if (app.Services.GetRequiredService<GeZiState>().GetSettings().AutoResume)
{
    var mgr = app.Services.GetRequiredService<DownloadManager>();
    _ = Task.Run(async () =>
    {
        try
        {
            int started = await mgr.ResumePendingAsync();
            if (started > 0)
                Console.WriteLine($"[GeZi] 自动续传已启动 {started} 个待续传任务");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GeZi] 自动续传失败：{ex.Message}");
        }
    });
}

app.Run();

// 登录端点请求体可为空（旧前端 qr/start 不带 kind）；解析失败按空处理走参数校验
static async Task<JsonElement?> ReadJsonBodyAsync(HttpContext ctx)
{
    try
    {
        if (ctx.Request.ContentLength == 0)
            return null;
        var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
        return doc.RootElement.Clone();
    }
    catch
    {
        return null;
    }
}

static object LoginResultDto(LoginSaveResult saved, string successMessage, string warning = "")
{
    string message = saved.Validated
        ? (string.IsNullOrEmpty(saved.Error) ? successMessage : saved.Error)
        : saved.Error;
    if (!string.IsNullOrEmpty(warning))
        message = string.IsNullOrEmpty(message) ? warning : message + "；" + warning;
    return new
    {
        ok = saved.Validated,
        loggedIn = saved.Validated,
        stage = saved.Validated ? "LoggedIn" : "ValidateFailed",
        nick = saved.Nick,
        accountId = saved.Record?.Id ?? "",
        message,
        error = saved.Validated ? "" : message,
    };
}

// 入参安全取值统一走 JsonSafe：字段 null/缺失/字符串数字都不抛。
// 🚨 JsonElement.TryGetInt64 对非 Number 值会直接抛 InvalidOperationException
//（夸克条目 size:null 真机踩过），绝不能裸调。
static string GetStr(JsonElement root, string name) => JsonSafe.GetString(root, name);

static long GetLong(JsonElement root, string name) => JsonSafe.GetInt64(root, name);

static int GetInt(JsonElement root, string name, int fallback)
    => JsonSafe.GetInt32(root, name, fallback);

static bool GetBool(JsonElement root, string name) => JsonSafe.GetBool(root, name);

// 新 API 统一错误：中文消息 + 400，前端读 error 字段展示。
// 英文内部异常经 ApiErrorText 映射为中文提示，细节记日志。
static IResult ApiError(Exception ex)
{
    string friendly = ApiErrorText.Friendly(ex);
    if (friendly != ex.Message)
        WebLog.Instance.Warn("api",
            "内部异常 " + ex.GetType().Name + ": " + WebLog.RedactExtra(ex.Message));
    return Results.BadRequest(new { ok = false, error = friendly });
}

// 条目数组入参（drive/expand、drive/download、links 共用字段形态）
static List<PanFileEntry> ParseEntries(JsonElement root, string name)
{
    var files = new List<PanFileEntry>();
    if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Array)
    {
        foreach (var f in el.EnumerateArray())
        {
            files.Add(new PanFileEntry
            {
                Fid = GetStr(f, "fid"),
                Name = GetStr(f, "name"),
                Size = JsonSafe.GetInt64(f, "size"),
                IsDir = GetBool(f, "isDir"),
                Token = GetStr(f, "token"),
                Md5 = GetStr(f, "md5"),
                RelativePath = GetStr(f, "relativePath"),
            });
        }
    }
    return files;
}

static PanShareRef ParseShareRefEl(JsonElement share) => new PanShareRef
{
    Kind = Enum.TryParse<PanKind>(GetStr(share, "kind"), true, out var k) ? k : PanKind.Quark,
    ShareId = GetStr(share, "shareId"),
    Passcode = GetStr(share, "passcode"),
    StartFid = string.IsNullOrEmpty(GetStr(share, "startFid")) ? "0" : GetStr(share, "startFid"),
    RawUrl = GetStr(share, "rawUrl"),
};
