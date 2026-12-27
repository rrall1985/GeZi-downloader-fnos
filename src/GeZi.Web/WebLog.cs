// GeZi Web — 运行日志环形缓冲 + 可选落盘
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using GeZi.Core.Support;
using Microsoft.Extensions.Logging;
using MsLogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace GeZi.Web;

/// <summary>一条 Web 运行日志（已脱敏，可直接给前端/诊断包）。</summary>
public sealed class WebLogEntry
{
    public long Seq { get; set; }
    /// <summary>Unix 毫秒。</summary>
    public long At { get; set; }
    /// <summary>debug / info / warn / error。</summary>
    public string Level { get; set; } = "info";
    public string Category { get; set; } = "";
    public string Message { get; set; } = "";

    public object ToDto() => new
    {
        seq = Seq,
        at = At,
        level = Level,
        category = Category,
        message = Message,
    };

    public string ToLine()
    {
        string time = DateTimeOffset.FromUnixTimeMilliseconds(At)
            .ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff");
        return $"{time} [{Level}] [{Category}] {Message}";
    }
}

/// <summary>
/// Web 版运行日志：容量 2000 的环形缓冲（静态单例），写入时先经
/// <see cref="LogRedactor.Redact"/> 再叠加 pwd/passcode/提取码参数脱敏，
/// 因此直链签名、Cookie、提取码不会进缓冲、落盘文件与诊断包。
/// 可选落盘到状态目录 logs/gezi-web.log（追加、2MB 轮转保留 3 份），
/// 写失败只吞掉，绝不影响主流程。
/// </summary>
public sealed class WebLog
{
    public const int Capacity = 2000;
    public const long MaxFileBytes = 2L * 1024 * 1024;
    public const int KeepFiles = 3;

    /// <summary>进程级单例（Program 注册 ILoggerProvider 与显式日志共用）。</summary>
    public static readonly WebLog Instance = new WebLog();

    private readonly object _lock = new();
    private readonly Queue<WebLogEntry> _entries = new();
    private long _seq;
    private string _logDir;

    public WebLog() { }

    /// <summary>
    /// 启用落盘：状态目录下 logs/gezi-web.log。重复调用只更新目录。
    /// 目录创建失败不抛（内存缓冲照常工作）。
    /// </summary>
    public void EnableFileSink(string stateDir)
    {
        if (string.IsNullOrWhiteSpace(stateDir)) return;
        lock (_lock)
        {
            try
            {
                _logDir = Path.Combine(stateDir, "logs");
                Directory.CreateDirectory(_logDir);
            }
            catch { _logDir = null; }
        }
    }

    public WebLogEntry Debug(string category, string message) => Write("debug", category, message);
    public WebLogEntry Info(string category, string message) => Write("info", category, message);
    public WebLogEntry Warn(string category, string message) => Write("warn", category, message);
    public WebLogEntry Error(string category, string message) => Write("error", category, message);

    public WebLogEntry Write(string level, string category, string message)
    {
        var entry = new WebLogEntry
        {
            At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Level = NormalizeLevel(level),
            Category = category ?? "",
            Message = RedactExtra(message ?? ""),
        };
        lock (_lock)
        {
            entry.Seq = ++_seq;
            _entries.Enqueue(entry);
            while (_entries.Count > Capacity)
                _entries.Dequeue();
            AppendToFileLocked(entry);
        }
        return entry;
    }

    /// <summary>
    /// 增量拉取：返回 seq &gt; after 的条目（升序），最多 limit 条。
    /// level 过滤语义：<b>该级别及以上</b>（如 warn = warn+error），
    /// 空/未知级别 = 不过滤。total 为缓冲内当前总条数（未过滤）。
    /// </summary>
    public (List<WebLogEntry> entries, long lastSeq, int total) Query(
        long after = 0, string level = null, int limit = 500)
    {
        int minRank = LevelRank(level); // 未知/空 = -1 不过滤
        if (limit < 1) limit = 1;
        if (limit > Capacity) limit = Capacity;
        lock (_lock)
        {
            var result = new List<WebLogEntry>();
            foreach (var e in _entries)
            {
                if (e.Seq <= after) continue;
                if (minRank >= 0 && LevelRank(e.Level) < minRank) continue;
                result.Add(e);
                if (result.Count >= limit) break;
            }
            return (result, _seq, _entries.Count);
        }
    }

    /// <summary>最近 limit 条（诊断包用），升序。</summary>
    public List<WebLogEntry> Recent(int limit)
    {
        lock (_lock)
        {
            var all = new List<WebLogEntry>(_entries);
            if (all.Count > limit)
                all.RemoveRange(0, all.Count - limit);
            return all;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            // seq 不重置：前端增量拉取的 after 游标不会因清空而错乱
        }
    }

    public int Count
    {
        get { lock (_lock) return _entries.Count; }
    }

    public long LastSeq
    {
        get { lock (_lock) return _seq; }
    }

    public static string NormalizeLevel(string level)
    {
        switch ((level ?? "").Trim().ToLowerInvariant())
        {
            case "debug":
            case "trace":
                return "debug";
            case "warn":
            case "warning":
                return "warn";
            case "error":
            case "critical":
            case "fatal":
                return "error";
            default:
                return "info";
        }
    }

    /// <summary>级别序：debug 0 / info 1 / warn 2 / error 3；未知返回 -1。</summary>
    public static int LevelRank(string level)
    {
        switch ((level ?? "").Trim().ToLowerInvariant())
        {
            case "debug":
            case "trace":
                return 0;
            case "info":
            case "information":
                return 1;
            case "warn":
            case "warning":
                return 2;
            case "error":
            case "critical":
            case "fatal":
                return 3;
            default:
                return -1;
        }
    }

    // ---- 脱敏：LogRedactor 之外再叠加提取码类参数 ----
    // LogRedactor 已覆盖直链签名（sign/st/Signature/auth_key/token…）、
    // Cookie/Authorization 头与 JWT；这里补 pwd/passcode/password/code
    // 查询参数与中文「提取码：xxxx」文案（提取码本身就是凭据）。
    private static readonly Regex PasscodeQuery = new Regex(
        @"(?<![A-Za-z0-9])(?<name>pwd|passcode|password|share_pwd|code)=(?<value>[^&\s""'<>]{1,64})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PasscodeCn = new Regex(
        @"(?<name>提取码|提取碼|访问码|訪問碼|分享码|口令|密码|密碼)\s*[=:：]\s*(?<value>[A-Za-z0-9]{1,16})",
        RegexOptions.Compiled);

    // __pus/__puus 等 Cookie 键值（LogRedactor 对 __puus/__pus 已覆盖，
    // 这里补 ctoken / pan_token 之外的常见会话键，纵深防御）
    private static readonly Regex CookiePair = new Regex(
        @"(?<![A-Za-z0-9_])(?<name>__pus|__puus|ctoken|sessionid|sid)=(?<value>[^;\s""'<>]{4,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>完整脱敏（纯函数）：LogRedactor + 提取码/Cookie 叠加。幂等。</summary>
    public static string RedactExtra(string text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        string s = LogRedactor.Redact(text);
        s = PasscodeQuery.Replace(s, m =>
            m.Groups["name"].Value + "=" + LogRedactor.Mask);
        s = PasscodeCn.Replace(s, m =>
            m.Groups["name"].Value + "：" + LogRedactor.Mask);
        s = CookiePair.Replace(s, m =>
            m.Groups["name"].Value + "=" + LogRedactor.Mask);
        return s;
    }

    // ---- 落盘：追加 + 2MB 轮转保留 3 份（.1/.2/.3，越小越新） ----

    private void AppendToFileLocked(WebLogEntry entry)
    {
        if (_logDir == null) return;
        try
        {
            string path = Path.Combine(_logDir, "gezi-web.log");
            var info = new FileInfo(path);
            if (info.Exists && info.Length >= MaxFileBytes)
                RotateLocked(path);
            File.AppendAllText(path, entry.ToLine() + "\n", Encoding.UTF8);
        }
        catch
        {
            // 写失败不影响主流程（磁盘满/权限等）；下次写入再试
        }
    }

    private void RotateLocked(string path)
    {
        try
        {
            string oldest = path + "." + KeepFiles;
            if (File.Exists(oldest)) File.Delete(oldest);
            for (int i = KeepFiles - 1; i >= 1; i--)
            {
                string src = path + "." + i;
                if (File.Exists(src)) File.Move(src, path + "." + (i + 1));
            }
            if (File.Exists(path)) File.Move(path, path + ".1");
        }
        catch { /* 轮转失败则继续追加原文件 */ }
    }
}

/// <summary>
/// 把 ASP.NET / Microsoft.Extensions.Logging 的日志接入 <see cref="WebLog"/>。
/// Program 里与控制台 provider 并存注册（控制台输出保留）。
/// 类别名过长时只留最后一段，避免日志页被命名空间淹没。
/// 框架类别（Microsoft.* / System.*）只收 warn 及以上：每个 HTTP 请求
/// 框架会打约 6 条 info，全收会把 2000 条环形缓冲迅速冲掉、淹没业务事件，
/// 且 /api/logs 自身的请求日志会让增量拉取永远非空、清空立刻回填。
/// </summary>
public sealed class WebLogLoggerProvider : ILoggerProvider
{
    private readonly WebLog _log;

    public WebLogLoggerProvider(WebLog log = null)
    {
        _log = log ?? WebLog.Instance;
    }

    public ILogger CreateLogger(string categoryName)
        => new WebLogLogger(_log, categoryName ?? "");

    public void Dispose() { }

    internal static string ShortCategory(string category)
    {
        if (string.IsNullOrEmpty(category)) return "";
        int dot = category.LastIndexOf('.');
        return dot >= 0 && dot < category.Length - 1
            ? category.Substring(dot + 1)
            : category;
    }

    private sealed class WebLogLogger : ILogger
    {
        private readonly WebLog _log;
        private readonly string _category;
        private readonly bool _frameworkCategory;

        public WebLogLogger(WebLog log, string category)
        {
            _log = log;
            _category = ShortCategory(category);
            _frameworkCategory =
                category.StartsWith("Microsoft.", StringComparison.Ordinal)
                || category.StartsWith("System.", StringComparison.Ordinal);
        }

        public IDisposable BeginScope<TState>(TState state) => null;

        public bool IsEnabled(MsLogLevel logLevel)
            => logLevel != MsLogLevel.None
               && (!_frameworkCategory || logLevel >= MsLogLevel.Warning);

        public void Log<TState>(MsLogLevel logLevel, EventId eventId, TState state,
            Exception exception, Func<TState, Exception, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            string message;
            try
            {
                message = formatter != null ? formatter(state, exception) : state?.ToString();
            }
            catch { message = state?.ToString(); }
            if (string.IsNullOrEmpty(message) && exception == null) return;
            if (exception != null)
                message = (message ?? "") + " | " + exception.GetType().Name
                    + ": " + exception.Message;
            string level = logLevel switch
            {
                MsLogLevel.Trace or MsLogLevel.Debug => "debug",
                MsLogLevel.Warning => "warn",
                MsLogLevel.Error or MsLogLevel.Critical => "error",
                _ => "info",
            };
            _log.Write(level, _category, message ?? "");
        }
    }
}
