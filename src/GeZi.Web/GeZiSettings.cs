// GeZi Web — 用户设置模型（设置页后端）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GeZi.Core.Support;

namespace GeZi.Web;

/// <summary>
/// Web 版用户设置，持久化在 gezi.state.json 的 Settings 节点（与账号同文件，
/// 复用原子写）。代理密码加密落盘、DTO 不回显明文。
/// 默认值刻意保守：四网盘并发用实测安全值（夸克 512 / UC 256 / 阿里 64 /
/// 迅雷 16），而非 PanConnBudget 的测试期 4096 全放开；用户可在设置页调高。
/// </summary>
public sealed class GeZiSettings
{
    /// <summary>默认保存子目录（相对下载根 /downloads，空 = 根目录）。</summary>
    public string DownloadSubdir { get; set; } = "";

    /// <summary>全局限速（字节/秒），0 = 不限速。</summary>
    public long MaxBytesPerSecond { get; set; }

    /// <summary>同时下载任务数（1~16）。</summary>
    public int MaxConcurrentTasks { get; set; } = 3;

    /// <summary>默认单任务连接数，0 = 按文件大小自动；前端性能模式可单次覆盖。</summary>
    public int DefaultChunkCount { get; set; }

    /// <summary>全局并发天花板，0 = 自动推导（ConcurrencyBudget）。</summary>
    public int GlobalConcurrency { get; set; }

    public int QuarkConcurrency { get; set; } = 512;
    public int UcConcurrency { get; set; } = 256;
    public int AliyunConcurrency { get; set; } = 64;
    public int XunleiConcurrency { get; set; } = 16;

    /// <summary>代理模式：none（直连，默认）/ http / socks5 / system（环境变量代理）。</summary>
    public string ProxyMode { get; set; } = "none";
    public string ProxyHost { get; set; } = "";
    public int ProxyPort { get; set; }
    public string ProxyUsername { get; set; } = "";

    /// <summary>代理密码，落盘时 SecretProtector 加密；DTO 只给 hasProxyPassword。</summary>
    public string ProxyPassword { get; set; } = "";

    /// <summary>服务重启后自动继续待续传任务（默认关，手动确认更安全）。</summary>
    public bool AutoResume { get; set; }

    /// <summary>任务完成通知：island（页面内提示，默认）/ browser（浏览器通知）/ none。</summary>
    public string CompletionNotify { get; set; } = "island";

    /// <summary>历史任务保留条数上限（已完成/失败/取消，超出删最旧）。</summary>
    public int HistoryLimit { get; set; } = 200;

    public int PanConcurrencyFor(string panKind) => panKind switch
    {
        "Uc" => UcConcurrency,
        "Aliyun" => AliyunConcurrency,
        "Xunlei" => XunleiConcurrency,
        _ => QuarkConcurrency,
    };

    public GeZiSettings Clone() => (GeZiSettings)MemberwiseClone();

    /// <summary>校验并归一化；不合法抛 ArgumentException（消息可直接给前端）。</summary>
    public void ValidateAndNormalize()
    {
        DownloadSubdir = (DownloadSubdir ?? "").Trim().Trim('/');
        if (DownloadSubdir.Contains("..") || Path.IsPathRooted(DownloadSubdir)
            || DownloadSubdir.Contains('\\'))
            throw new ArgumentException("下载子目录必须是下载根目录内的相对路径，不能包含 .. 或绝对路径");
        // 归一化 "." 与空段（a/./b、a//b → a/b），与目录浏览的相对路径口径一致
        DownloadSubdir = string.Join("/", DownloadSubdir.Split('/')
            .Where(seg => seg.Length > 0 && seg != "."));
        // 复用下载路径穿越校验（相对根目录解析）
        DownloadManager.ResolveDownloadPath(DownloadSubdir);
        // 已存在的子目录若是（或途经）指向根外的符号链接，拒绝保存，
        // 否则下载会写出下载根；尚不存在的子目录允许保存，下载时再建。
        string subFull = DownloadManager.ResolveDownloadPath(DownloadSubdir);
        if (DownloadSubdir.Length > 0
            && (Directory.Exists(subFull)
                || new DirectoryInfo(subFull).LinkTarget != null))
            DownloadDirBrowser.ResolveUnderRoot(
                DownloadManager.DownloadRoot, DownloadSubdir);

        if (MaxBytesPerSecond < 0)
            throw new ArgumentException("全局限速不能为负数");
        MaxConcurrentTasks = Math.Clamp(MaxConcurrentTasks, 1, 16);
        DefaultChunkCount = Math.Clamp(DefaultChunkCount, 0, 4096);
        GlobalConcurrency = Math.Clamp(GlobalConcurrency, 0, 16384);
        QuarkConcurrency = Math.Clamp(QuarkConcurrency, 1, 4096);
        UcConcurrency = Math.Clamp(UcConcurrency, 1, 4096);
        AliyunConcurrency = Math.Clamp(AliyunConcurrency, 1, 4096);
        XunleiConcurrency = Math.Clamp(XunleiConcurrency, 1, 4096);
        HistoryLimit = Math.Clamp(HistoryLimit, 10, 1000);

        ProxyMode = (ProxyMode ?? "none").Trim().ToLowerInvariant();
        if (ProxyMode is not ("none" or "http" or "socks5" or "system"))
            throw new ArgumentException("代理模式只能是 none / http / socks5 / system");
        ProxyHost = (ProxyHost ?? "").Trim();
        ProxyUsername = (ProxyUsername ?? "").Trim();
        if (ProxyMode is "http" or "socks5")
        {
            if (string.IsNullOrEmpty(ProxyHost)
                || ProxyHost.Contains('/') || ProxyHost.Contains(' ') || ProxyHost.Contains('@'))
                throw new ArgumentException("请填写有效的代理主机（不含协议与路径）");
            if (ProxyPort < 1 || ProxyPort > 65535)
                throw new ArgumentException("代理端口必须在 1~65535 之间");
        }

        CompletionNotify = (CompletionNotify ?? "island").Trim().ToLowerInvariant();
        if (CompletionNotify is not ("island" or "browser" or "none"))
            throw new ArgumentException("完成通知方式只能是 island / browser / none");
    }

    /// <summary>前端 DTO：代理密码永不回显，只给是否已设置。</summary>
    public object ToDto() => new
    {
        downloadSubdir = DownloadSubdir,
        maxBytesPerSecond = MaxBytesPerSecond,
        maxConcurrentTasks = MaxConcurrentTasks,
        defaultChunkCount = DefaultChunkCount,
        globalConcurrency = GlobalConcurrency,
        quarkConcurrency = QuarkConcurrency,
        ucConcurrency = UcConcurrency,
        aliyunConcurrency = AliyunConcurrency,
        xunleiConcurrency = XunleiConcurrency,
        proxyMode = ProxyMode,
        proxyHost = ProxyHost,
        proxyPort = ProxyPort,
        proxyUsername = ProxyUsername,
        hasProxyPassword = !string.IsNullOrEmpty(SecretProtector.UnprotectField(ProxyPassword ?? "")),
        autoResume = AutoResume,
        completionNotify = CompletionNotify,
        historyLimit = HistoryLimit,
    };

    /// <summary>
    /// 把设置注入进程级开关：代理（NetworkOptions，后续新建 handler 生效）、
    /// 全局限速令牌桶（立即生效，含在跑任务）、调度器档位。
    /// 并发上限/同时任务数由 DownloadManager 在建任务与闸门处读取。
    /// </summary>
    public void ApplyToRuntime()
    {
        NetworkOptions.ConfigureProxy(ProxyMode, ProxyHost, ProxyPort,
            ProxyUsername, SecretProtector.UnprotectField(ProxyPassword ?? ""));
        GeZi.DownloadEngine.Framework.DownloadConfiguration
            .SetGlobalRateLimit(MaxBytesPerSecond);
        GeZi.DownloadEngine.DownloadScheduler.ExplicitTier = GlobalConcurrency;
        GeZi.DownloadEngine.DownloadScheduler.PlannedTasks = MaxConcurrentTasks;
    }
}
