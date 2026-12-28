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
/// 默认值刻意保守：八网盘并发用实测/上游安全值（夸克 512 / UC 256 / 阿里 64 /
/// 迅雷 16 / 移动云盘 64 / 115 2048（上游）/ 天翼 32（上游）/ PikPak 64），
/// 而非 PanConnBudget 的测试期 4096 全放开；用户可在设置页调高。
/// 旧设置 JSON 无新字段时取属性默认值，向后兼容。
/// </summary>
public sealed class GeZiSettings
{
    /// <summary>
    /// 默认保存目录存储值：旧相对路径 = 默认下载根内子目录（空 = 根）；
    /// "@&lt;rootId&gt;/相对" = 已授权目录内子目录（见 DownloadRoots）。
    /// </summary>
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
    public int C139Concurrency { get; set; } = 64;
    public int Pan115Concurrency { get; set; } = 2048;
    public int TianyiConcurrency { get; set; } = 32;
    public int PikPakConcurrency { get; set; } = 64;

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

    /// <summary>
    /// 下载完成后做全量哈希校验（SHA256 优先，其次 MD5，取直链给出的
    /// 期望值；接口没给哈希时只做大小+分片覆盖校验）。默认关：
    /// 全量读一遍文件在大文件/机械盘上要几十秒到几分钟，关时只做
    /// 大小校验 + .geziresume 清理确认（毫秒级）。0.0.11 新增，
    /// 旧设置 JSON 无此字段时为 false，向后兼容。
    /// </summary>
    public bool VerifyHashOnComplete { get; set; }

    public int PanConcurrencyFor(string panKind) => panKind switch
    {
        "Uc" => UcConcurrency,
        "Aliyun" => AliyunConcurrency,
        "Xunlei" => XunleiConcurrency,
        "C139" => C139Concurrency,
        "Pan115" => Pan115Concurrency,
        "Tianyi" => TianyiConcurrency,
        "PikPak" => PikPakConcurrency,
        _ => QuarkConcurrency,
    };

    public GeZiSettings Clone() => (GeZiSettings)MemberwiseClone();

    /// <summary>校验并归一化；不合法抛 ArgumentException（消息可直接给前端）。</summary>
    public void ValidateAndNormalize() => ValidateAndNormalize(false);

    /// <summary>
    /// allowUnavailableRoot：保存值与现存设置相同、但其授权根当前不可用
    /// （取消授权/未重启生效）时放行，避免用户改不了其它设置；下载建
    /// 任务时仍会明确报错。格式与穿越校验不放宽。
    /// </summary>
    public void ValidateAndNormalize(bool allowUnavailableRoot)
    {
        // 输入可为旧相对路径、"@<rootId>/相对" 或 NAS 显示路径，
        // 统一归一化回存储格式（"." 与空段清洗、".." 拒绝在内）。
        var roots = DownloadManager.Roots;
        var (rootId, relative) =
            DownloadRoots.NormalizeInput(DownloadSubdir, roots);
        DownloadSubdir = DownloadRoots.FormatStoredPath(rootId, relative);
        var root = DownloadRoots.Find(roots, rootId);
        if (root == null)
        {
            if (!allowUnavailableRoot)
                throw DownloadRoots.RootUnavailable(rootId);
        }
        else
        {
            // 锁在对应根内解析：已存在的子目录若是（或途经）指向根外
            // 的符号链接拒绝保存；尚不存在的子目录允许，下载时再建。
            DownloadDirBrowser.ResolveUnderRoot(root.ContainerPath, relative);
        }

        if (MaxBytesPerSecond < 0)
            throw new ArgumentException("全局限速不能为负数");
        MaxConcurrentTasks = Math.Clamp(MaxConcurrentTasks, 1, 16);
        DefaultChunkCount = Math.Clamp(DefaultChunkCount, 0, 4096);
        GlobalConcurrency = Math.Clamp(GlobalConcurrency, 0, 16384);
        QuarkConcurrency = Math.Clamp(QuarkConcurrency, 1, 4096);
        UcConcurrency = Math.Clamp(UcConcurrency, 1, 4096);
        AliyunConcurrency = Math.Clamp(AliyunConcurrency, 1, 4096);
        XunleiConcurrency = Math.Clamp(XunleiConcurrency, 1, 4096);
        C139Concurrency = Math.Clamp(C139Concurrency, 1, 4096);
        Pan115Concurrency = Math.Clamp(Pan115Concurrency, 1, 4096);
        TianyiConcurrency = Math.Clamp(TianyiConcurrency, 1, 4096);
        PikPakConcurrency = Math.Clamp(PikPakConcurrency, 1, 4096);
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
        // 输入框回填的可读 NAS 路径（保存时后端再映射回存储格式）；
        // 根不可用时回退存储值本身，前端据此提示重新选择。
        downloadSubdirDisplay = DownloadRoots.ToDisplayStoredPath(
            DownloadSubdir, DownloadManager.Roots),
        maxBytesPerSecond = MaxBytesPerSecond,
        maxConcurrentTasks = MaxConcurrentTasks,
        defaultChunkCount = DefaultChunkCount,
        globalConcurrency = GlobalConcurrency,
        quarkConcurrency = QuarkConcurrency,
        ucConcurrency = UcConcurrency,
        aliyunConcurrency = AliyunConcurrency,
        xunleiConcurrency = XunleiConcurrency,
        c139Concurrency = C139Concurrency,
        pan115Concurrency = Pan115Concurrency,
        tianyiConcurrency = TianyiConcurrency,
        pikpakConcurrency = PikPakConcurrency,
        proxyMode = ProxyMode,
        proxyHost = ProxyHost,
        proxyPort = ProxyPort,
        proxyUsername = ProxyUsername,
        hasProxyPassword = !string.IsNullOrEmpty(SecretProtector.UnprotectField(ProxyPassword ?? "")),
        autoResume = AutoResume,
        completionNotify = CompletionNotify,
        historyLimit = HistoryLimit,
        verifyHashOnComplete = VerifyHashOnComplete,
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
