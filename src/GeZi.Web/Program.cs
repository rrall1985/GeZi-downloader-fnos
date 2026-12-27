// GeZi Web — 鸽子下载 Linux / 飞牛 fnOS 版
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers;
using GeZi.Providers.Shared;
using GeZi.Providers.Qr;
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
WebLog.Instance.Info("startup", "GeZi Web 服务启动");

string gatewayPrefix = (Environment.GetEnvironmentVariable("GATEWAY_PREFIX") ?? "").TrimEnd('/');
string webPassword = Environment.GetEnvironmentVariable("GEZI_WEB_PASSWORD") ?? "";
var qrSessions = new ConcurrentDictionary<string, LoginQrService>();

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

// 独立端口鉴权
app.Use(async (ctx, next) =>
{
    // 网关已校验 NAS 登录态，通过可信 Header 传递用户身份
    bool fromGateway = ctx.Request.Headers.ContainsKey("X-Trim-Userid");
    if (!fromGateway && !string.IsNullOrEmpty(webPassword))
    {
        string auth = ctx.Request.Headers.Authorization.ToString();
        bool ok = false;
        if (auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth.Substring(6)));
                int sep = decoded.IndexOf(':');
                if (sep >= 0 && decoded.Substring(sep + 1) == webPassword)
                    ok = true;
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

string Version = "2.4.8-fnos";

app.MapGet("/api/status", (GeZiState state, DownloadManager mgr) => Results.Ok(new
{
    name = "鸽子下载 · 飞牛版",
    version = Version,
    framework = "GeZi.Core / DownloadEngine / Providers (.NET 8, Linux)",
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
    PanKind kind = Enum.TryParse<PanKind>(root.TryGetProperty("kind", out var k) ? k.GetString() : "", true, out var parsed)
        ? parsed : throw new ArgumentException("未知网盘类型");
    string id = root.TryGetProperty("id", out var i) ? i.GetString() : null;
    string label = root.TryGetProperty("label", out var l) ? l.GetString() : "";
    var cred = new PanCredential
    {
        QuarkCookie = GetStr(root, "quarkCookie"),
        UcCookie = GetStr(root, "ucCookie"),
        RefreshToken = GetStr(root, "refreshToken"),
        AccessToken = GetStr(root, "accessToken"),
        AliyunDeviceId = GetStr(root, "aliyunDeviceId"),
        AliyunDevicePrivateKey = GetStr(root, "aliyunDevicePrivateKey"),
        PanToken = GetStr(root, "panToken"),
        CaptchaToken = GetStr(root, "captchaToken"),
        DeviceId = GetStr(root, "deviceId"),
    };
    if (!cred.HasAny)
        throw new ArgumentException("请至少填写一项登录凭据");
    var rec = state.UpsertAccount(kind, id, label, cred);
    WebLog.Instance.Info("account", $"保存账号 id={rec.Id} kind={kind}");
    return Results.Ok(rec.ToPublicDto());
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

    var share = root.GetProperty("share");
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
                Size = f.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0,
                Token = GetStr(f, "token"),
                Md5 = GetStr(f, "md5"),
                RelativePath = GetStr(f, "relativePath"),
            });
        }
    }

    string dir = GetStr(root, "destDir");
    int? chunks = null;
    if (root.TryGetProperty("chunkCount", out var c) && c.TryGetInt32(out var ci) && ci > 0)
        chunks = ci;

    return Results.Ok(await mgr.StartDownloadsAsync(shareRef, files, account, dir, chunks));
});

app.MapGet("/api/tasks", (DownloadManager mgr) => Results.Ok(mgr.ListJobs()));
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
            ProxyMode = GetStr(root, "proxyMode"),
            ProxyHost = GetStr(root, "proxyHost"),
            ProxyPort = GetInt(root, "proxyPort", 0),
            ProxyUsername = GetStr(root, "proxyUsername"),
            AutoResume = GetBool(root, "autoResume"),
            CompletionNotify = GetStr(root, "completionNotify"),
            HistoryLimit = GetInt(root, "historyLimit", cur.HistoryLimit),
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
        if (root.TryGetProperty("chunkCount", out var c) && c.TryGetInt32(out var ci) && ci > 0)
            chunks = ci;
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
                    Size = it.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var n) ? n : 0,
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

// 夸克扫码登录（无需 WebView2，走内置 OpenSSL 通道）
app.MapPost("/api/qr/start", async () =>
{
    var svc = new LoginQrService();
    var (ok, token, qrUrl, error) = await svc.GetQrCodeAsync();
    if (!ok)
    {
        svc.Dispose();
        return Results.BadRequest(new { ok = false, error });
    }
    qrSessions[token] = svc;
    return Results.Ok(new { ok = true, token, qrUrl });
});

app.MapPost("/api/qr/poll", async (HttpContext ctx, GeZiState state) =>
{
    var body = await JsonDocument.ParseAsync(ctx.Request.Body);
    string token = GetStr(body.RootElement, "token");
    if (!qrSessions.TryGetValue(token, out var svc))
        return Results.BadRequest(new { ok = false, error = "二维码会话已失效，请重新获取" });

    var poll = await svc.PollForTicketWithStatusAsync(token, timeoutSeconds: 45);
    if (poll.Stage == QrLoginStage.GotTicket && !string.IsNullOrEmpty(poll.Ticket))
    {
        var (ok, cookie, error) = await svc.ExchangeTicketAsync(poll.Ticket);
        qrSessions.TryRemove(token, out _);
        svc.Dispose();
        if (ok && !string.IsNullOrEmpty(cookie))
        {
            var qrRec = state.UpsertAccount(PanKind.Quark, null, "夸克网盘（扫码登录）",
                new PanCredential { QuarkCookie = cookie });
            WebLog.Instance.Info("account", $"扫码登录保存账号 id={qrRec.Id} kind=Quark");
            return Results.Ok(new { ok = true, stage = "GotTicket", loggedIn = true });
        }
        return Results.Ok(new { ok = false, stage = "GotTicket", error });
    }
    if (poll.Stage == QrLoginStage.Expired)
    {
        qrSessions.TryRemove(token, out _);
        svc.Dispose();
    }
    return Results.Ok(new { ok = true, stage = poll.Stage.ToString(), message = poll.Message });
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
// 否则 chmod 会因文件不存在而静默失败（曾导致 Socket 权限停留在 755）
app.Lifetime.ApplicationStarted.Register(() =>
{
    if (string.IsNullOrWhiteSpace(gatewaySocket)) return;
    try
    {
        File.SetUnixFileMode(gatewaySocket,
            UnixFileMode.UserRead | UnixFileMode.UserWrite |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
        Console.WriteLine($"[GeZi] Socket 权限已设为 666: {gatewaySocket}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[GeZi] 设置 Socket 权限失败: {ex.Message}");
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

static string GetStr(JsonElement root, string name)
    => root.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetString() ?? "" : "";

static long GetLong(JsonElement root, string name)
    => root.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;

static int GetInt(JsonElement root, string name, int fallback)
    => root.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;

static bool GetBool(JsonElement root, string name)
    => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

// 新 API 统一错误：中文消息（脱敏后）+ 400，前端读 error 字段展示
static IResult ApiError(Exception ex)
    => Results.BadRequest(new { ok = false, error = WebLog.RedactExtra(ex.Message) });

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
                Size = f.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0,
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
