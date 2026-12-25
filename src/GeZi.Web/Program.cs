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

string gatewayPrefix = Environment.GetEnvironmentVariable("GATEWAY_PREFIX") ?? "";
string webPassword = Environment.GetEnvironmentVariable("GEZI_WEB_PASSWORD") ?? "";
var qrSessions = new ConcurrentDictionary<string, LoginQrService>();

// 统一网关路径前缀剥离 + 独立端口鉴权
app.Use(async (ctx, next) =>
{
    if (!string.IsNullOrWhiteSpace(gatewayPrefix)
        && ctx.Request.Path.StartsWithSegments(gatewayPrefix, out var rest))
    {
        // 关键：入口 url 不带末尾斜杠时（/app/gezi-downloader），剥离前缀后路径为空，
        // 会被静态文件中间件当作"缺斜杠的目录"而 301 跳到站点根 → 在飞牛里打开变成桌面。
        // 必须把空路径归一化为 "/"，直接返回应用首页。
        ctx.Request.Path = string.IsNullOrEmpty(rest.Value) ? "/" : rest;
    }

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

string Version = "2.4.5-fnos.1";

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
    runningTasks = mgr.ListJobs().Count(j =>
    {
        var d = (Dictionary<string, object>)j;
        return (string)d["status"] == "downloading" || (string)d["status"] == "queued";
    }),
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
    return Results.Ok(rec.ToPublicDto());
});

app.MapDelete("/api/accounts/{id}", (string id, GeZiState state) =>
    Results.Ok(new { deleted = state.DeleteAccount(id) }));

app.MapPost("/api/share/parse", async (HttpContext ctx, GeZiState state, DownloadManager mgr) =>
{
    var body = await JsonDocument.ParseAsync(ctx.Request.Body);
    string text = GetStr(body.RootElement, "text");
    string passcode = GetStr(body.RootElement, "passcode");
    string accountId = GetStr(body.RootElement, "accountId");
    var account = state.FindAccount(accountId);
    return Results.Ok(await mgr.ParseShareAsync(text, passcode, account));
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
app.MapPost("/api/tasks/{id}/resume", (string id, DownloadManager mgr) =>
    Results.Ok(new { ok = mgr.Resume(id) }));
app.MapPost("/api/tasks/{id}/cancel", (string id, DownloadManager mgr) =>
    Results.Ok(new { ok = mgr.Cancel(id) }));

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
            state.UpsertAccount(PanKind.Quark, null, "夸克网盘（扫码登录）",
                new PanCredential { QuarkCookie = cookie });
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

app.Run();

static string GetStr(JsonElement root, string name)
    => root.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.GetString() ?? "" : "";
