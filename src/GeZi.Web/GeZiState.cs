// GeZi Web — 账号与任务状态持久化
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using GeZi.Core.Api;
using GeZi.Core.Support;
using GeZi.Providers;
using GeZi.Providers.Shared;

namespace GeZi.Web;

public sealed class AccountRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public PanKind Kind { get; set; }
    public string Label { get; set; } = "";

    // 敏感字段落盘时全部经 SecretProtector（AES-256-GCM）加密
    public string QuarkCookie { get; set; } = "";
    public string UcCookie { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string AliyunDeviceId { get; set; } = "";
    public string AliyunDevicePrivateKey { get; set; } = "";
    public string PanToken { get; set; } = "";
    public string XunleiRefreshToken { get; set; } = "";
    public string CaptchaToken { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public string C139Cookie { get; set; } = "";
    public string Pan115Cookie { get; set; } = "";
    public string TianyiCookie { get; set; } = "";
    public string PikPakRefreshToken { get; set; } = "";
    /// <summary>PikPak 设备指纹（非凭据本身，与 DeviceId 一样明文存，须永久复用）。</summary>
    public string PikPakDeviceId { get; set; } = "";
    public long UpdatedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public PanCredential ToCredential()
    {
        return new PanCredential
        {
            QuarkCookie = SecretProtector.UnprotectField(QuarkCookie),
            UcCookie = SecretProtector.UnprotectField(UcCookie),
            RefreshToken = SecretProtector.UnprotectField(RefreshToken),
            AccessToken = SecretProtector.UnprotectField(AccessToken),
            AliyunDeviceId = AliyunDeviceId,
            AliyunDevicePrivateKey = SecretProtector.UnprotectField(AliyunDevicePrivateKey),
            PanToken = SecretProtector.UnprotectField(PanToken),
            XunleiRefreshToken = SecretProtector.UnprotectField(XunleiRefreshToken),
            CaptchaToken = SecretProtector.UnprotectField(CaptchaToken),
            DeviceId = DeviceId,
            C139Cookie = SecretProtector.UnprotectField(C139Cookie),
            Pan115Cookie = SecretProtector.UnprotectField(Pan115Cookie),
            TianyiCookie = SecretProtector.UnprotectField(TianyiCookie),
            PikPakRefreshToken = SecretProtector.UnprotectField(PikPakRefreshToken),
            PikPakDeviceId = PikPakDeviceId,
        };
    }

    public void FromCredential(PanCredential c)
    {
        QuarkCookie = SecretProtector.ProtectField(c.QuarkCookie ?? "");
        UcCookie = SecretProtector.ProtectField(c.UcCookie ?? "");
        RefreshToken = SecretProtector.ProtectField(c.RefreshToken ?? "");
        AccessToken = SecretProtector.ProtectField(c.AccessToken ?? "");
        AliyunDeviceId = c.AliyunDeviceId ?? "";
        AliyunDevicePrivateKey = SecretProtector.ProtectField(c.AliyunDevicePrivateKey ?? "");
        PanToken = SecretProtector.ProtectField(c.PanToken ?? "");
        XunleiRefreshToken = SecretProtector.ProtectField(c.XunleiRefreshToken ?? "");
        CaptchaToken = SecretProtector.ProtectField(c.CaptchaToken ?? "");
        DeviceId = c.DeviceId ?? "";
        C139Cookie = SecretProtector.ProtectField(c.C139Cookie ?? "");
        Pan115Cookie = SecretProtector.ProtectField(c.Pan115Cookie ?? "");
        TianyiCookie = SecretProtector.ProtectField(c.TianyiCookie ?? "");
        PikPakRefreshToken = SecretProtector.ProtectField(c.PikPakRefreshToken ?? "");
        PikPakDeviceId = c.PikPakDeviceId ?? "";
        UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    public AccountRecord Clone()
    {
        return new AccountRecord
        {
            Id = Id,
            Kind = Kind,
            Label = Label,
            QuarkCookie = QuarkCookie,
            UcCookie = UcCookie,
            RefreshToken = RefreshToken,
            AccessToken = AccessToken,
            AliyunDeviceId = AliyunDeviceId,
            AliyunDevicePrivateKey = AliyunDevicePrivateKey,
            PanToken = PanToken,
            XunleiRefreshToken = XunleiRefreshToken,
            CaptchaToken = CaptchaToken,
            DeviceId = DeviceId,
            C139Cookie = C139Cookie,
            Pan115Cookie = Pan115Cookie,
            TianyiCookie = TianyiCookie,
            PikPakRefreshToken = PikPakRefreshToken,
            PikPakDeviceId = PikPakDeviceId,
            UpdatedAt = UpdatedAt,
        };
    }

    public object ToPublicDto(string warning = null)
    {
        var c = ToCredential();
        return new
        {
            id = Id,
            kind = Kind.ToString(),
            kindName = PanUrlParser.DisplayNameOf(Kind),
            label = Label,
            hasCredential = c.HasAny,
            updatedAt = UpdatedAt,
            hint = PanProviderRegistry.CredentialHint(Kind),
            warning = warning ?? "",
        };
    }
}

public sealed class PersistedState
{
    public List<AccountRecord> Accounts { get; set; } = new();
    public GeZiSettings Settings { get; set; } = new();
    public List<PersistedJob> Jobs { get; set; } = new();
}

public sealed class GeZiState
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _path;
    private PersistedState _state = new();

    /// <summary>状态目录（gezi.state.json 所在目录；日志落盘 logs/ 子目录用）。</summary>
    public string StateDir { get; private set; }

    public GeZiState()
        : this(Environment.GetEnvironmentVariable("GEZI_STATE_DIR")
            ?? Environment.GetEnvironmentVariable("TRIM_PKGVAR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "GeZi"))
    {
    }

    /// <summary>指定状态目录构造（自测用临时目录，避免碰真实账号状态）。</summary>
    public GeZiState(string dir)
    {
        Directory.CreateDirectory(dir);
        StateDir = dir;
        _path = Path.Combine(dir, "gezi.state.json");
        Load();
    }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var s = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(_path), JsonOpts);
                if (s != null) _state = s;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GeZiState] 读取状态失败：{ex.Message}");
        }
    }

    private bool Save()
    {
        try
        {
            string tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(_state, JsonOpts));
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true); // 崩溃/断电时旧状态文件仍完整（原子替换兜底）
            }
            File.Move(tmp, _path, true);
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[GeZiState] 保存状态失败：{ex.Message}");
            return false;
        }
    }

    public List<object> ListAccounts()
    {
        lock (_lock)
        {
            var result = new List<object>();
            foreach (var a in _state.Accounts) result.Add(a.ToPublicDto());
            return result;
        }
    }

    /// <summary>全部账号记录（克隆，顺序即添加顺序；批量解析自动选账号/诊断包用）。</summary>
    public List<AccountRecord> ListAccountRecords()
    {
        lock (_lock)
        {
            var result = new List<AccountRecord>();
            foreach (var a in _state.Accounts) result.Add(a.Clone());
            return result;
        }
    }

    public AccountRecord FindAccount(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_lock)
        {
            // 返回克隆：回写会在锁内改字段，调用方拿着活引用读凭据可能撕裂
            foreach (var a in _state.Accounts)
                if (a.Id == id) return a.Clone();
            return null;
        }
    }

    /// <summary>
    /// 把 provider 内部刷新后的凭据快照回写到指定账号并持久化。
    /// 只合并非空且确有变化的字段（见 PanCredential.MergeNonEmptyFrom），
    /// 无变化不写盘——这就是防抖：续期事件可以随便触发，落盘只发生在
    /// 凭据真的轮换时（频率极低，且阿里 refresh_token 单次有效必须立即落盘，
    /// 不能攒批延迟）。日志只记账号 id 与字段名，绝不记值。
    /// 返回变化字段名列表；账号不存在或无变化返回空列表。
    /// </summary>
    public List<string> UpdateCredential(string accountId, PanCredential snapshot)
    {
        if (string.IsNullOrEmpty(accountId) || snapshot == null)
            return new List<string>();
        lock (_lock)
        {
            AccountRecord rec = null;
            foreach (var a in _state.Accounts)
                if (a.Id == accountId) { rec = a; break; }
            if (rec == null)
                return new List<string>();

            var current = rec.ToCredential();
            var changed = current.MergeNonEmptyFrom(snapshot);
            if (changed.Count == 0)
                return changed;

            rec.FromCredential(current);
            bool saved = Save();
            Console.WriteLine(
                $"[GeZiState] 凭据续期回写 account={accountId} fields={string.Join(",", changed)} saved={saved}");
            return changed;
        }
    }

    public AccountRecord UpsertAccount(PanKind kind, string id, string label, PanCredential cred)
    {
        lock (_lock)
        {
            AccountRecord rec = null;
            if (!string.IsNullOrEmpty(id))
            {
                foreach (var a in _state.Accounts)
                    if (a.Id == id) { rec = a; break; }
            }
            if (rec == null)
            {
                rec = new AccountRecord { Id = string.IsNullOrEmpty(id) ? Guid.NewGuid().ToString("N") : id, Kind = kind };
                _state.Accounts.Add(rec);
            }
            rec.Kind = kind;
            rec.Label = string.IsNullOrWhiteSpace(label) ? PanUrlParser.DisplayNameOf(kind) : label.Trim();
            rec.FromCredential(cred);
            Save();
            return rec.Clone();
        }
    }

    public bool DeleteAccount(string id)
    {
        lock (_lock)
        {
            int n = _state.Accounts.RemoveAll(a => a.Id == id);
            if (n > 0) Save();
            return n > 0;
        }
    }

    // ── 设置 ──────────────────────────────────────────────────────────

    public GeZiSettings GetSettings()
    {
        lock (_lock)
        {
            _state.Settings ??= new GeZiSettings();
            return _state.Settings.Clone();
        }
    }

    /// <summary>
    /// 保存设置。proxyPassword 语义：null = 保持原密码，空串 = 清除，
    /// 非空 = 加密后替换。校验失败抛 ArgumentException 且不落盘。
    /// </summary>
    public GeZiSettings UpdateSettings(GeZiSettings input, string proxyPassword)
    {
        if (input == null) throw new ArgumentException("设置不能为空");
        lock (_lock)
        {
            _state.Settings ??= new GeZiSettings();
            var next = input.Clone();
            next.ProxyPassword = proxyPassword == null
                ? _state.Settings.ProxyPassword
                : SecretProtector.ProtectField(proxyPassword);
            // 保存目录未改动但其授权根当前不可用时放行（见 GeZiSettings），
            // 否则取消授权后连其它设置都改不了；改动过则严格校验。
            bool subdirUnchanged = string.Equals(
                (input.DownloadSubdir ?? "").Trim(),
                (_state.Settings.DownloadSubdir ?? "").Trim(),
                StringComparison.Ordinal);
            next.ValidateAndNormalize(subdirUnchanged);
            _state.Settings = next;
            TrimHistoryLocked();
            Save();
            return next.Clone();
        }
    }

    // ── 任务持久化 ────────────────────────────────────────────────────

    public List<PersistedJob> ListJobs()
    {
        lock (_lock)
        {
            _state.Jobs ??= new List<PersistedJob>();
            var result = new List<PersistedJob>();
            foreach (var j in _state.Jobs) result.Add(j.Clone());
            return result;
        }
    }

    /// <summary>新增或更新一条任务记录并落盘；终态任务超上限时删最旧历史。</summary>
    public void UpsertJob(PersistedJob job)
    {
        if (job == null || string.IsNullOrEmpty(job.Id)) return;
        lock (_lock)
        {
            _state.Jobs ??= new List<PersistedJob>();
            job.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int i = _state.Jobs.FindIndex(j => j.Id == job.Id);
            if (i >= 0) _state.Jobs[i] = job.Clone();
            else _state.Jobs.Add(job.Clone());
            TrimHistoryLocked();
            Save();
        }
    }

    public bool DeleteJob(string id)
    {
        lock (_lock)
        {
            _state.Jobs ??= new List<PersistedJob>();
            int n = _state.Jobs.RemoveAll(j => j.Id == id);
            if (n > 0) Save();
            return n > 0;
        }
    }

    /// <summary>清空已结束（完成/失败/取消）任务，返回删除条数。</summary>
    public int ClearFinishedJobs()
    {
        lock (_lock)
        {
            _state.Jobs ??= new List<PersistedJob>();
            int n = _state.Jobs.RemoveAll(j => j.IsFinished);
            if (n > 0) Save();
            return n;
        }
    }

    // ── 备份导出/导入（0.0.11，加密信封见 SettingsBackup） ─────────────

    /// <summary>
    /// 导出载荷 JSON（明文只存在于内存，随即被 SettingsBackup 加密；
    /// 账号凭据/代理密码/提取码在此解密为明文进载荷，导出文件里
    /// 只有密文）。调用方绝不能把返回值落盘或记日志。
    /// </summary>
    public string BuildBackupPayload(string appVersion)
    {
        lock (_lock)
        {
            _state.Settings ??= new GeZiSettings();
            var settings = _state.Settings.Clone();
            settings.ProxyPassword =
                SecretProtector.UnprotectField(settings.ProxyPassword ?? "");

            var accounts = new List<object>();
            foreach (var a in _state.Accounts)
            {
                var c = a.ToCredential();
                accounts.Add(new
                {
                    id = a.Id,
                    kind = a.Kind.ToString(),
                    label = a.Label,
                    credential = new
                    {
                        quarkCookie = c.QuarkCookie ?? "",
                        ucCookie = c.UcCookie ?? "",
                        refreshToken = c.RefreshToken ?? "",
                        accessToken = c.AccessToken ?? "",
                        aliyunDeviceId = c.AliyunDeviceId ?? "",
                        aliyunDevicePrivateKey = c.AliyunDevicePrivateKey ?? "",
                        panToken = c.PanToken ?? "",
                        xunleiRefreshToken = c.XunleiRefreshToken ?? "",
                        captchaToken = c.CaptchaToken ?? "",
                        deviceId = c.DeviceId ?? "",
                        c139Cookie = c.C139Cookie ?? "",
                        pan115Cookie = c.Pan115Cookie ?? "",
                        tianyiCookie = c.TianyiCookie ?? "",
                        pikpakRefreshToken = c.PikPakRefreshToken ?? "",
                        pikpakDeviceId = c.PikPakDeviceId ?? "",
                    },
                });
            }

            var jobs = new List<PersistedJob>();
            foreach (var j in _state.Jobs ?? new List<PersistedJob>())
            {
                var clone = j.Clone();
                clone.SharePasscode = j.PlainPasscode();
                clone.FileToken = j.PlainFileToken();
                jobs.Add(clone);
            }

            return JsonSerializer.Serialize(new
            {
                version = SettingsBackup.CurrentVersion,
                exportedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                appVersion = appVersion ?? "",
                settings,
                accounts,
                jobs,
            });
        }
    }

    /// <summary>备份导入结果计数（给前端展示，不含任何凭据）。</summary>
    public sealed class BackupImportResult
    {
        public int AccountsAdded;
        public int AccountsOverwritten;
        public int AccountsSkipped;
        public int JobsAdded;
        public int JobsSkipped;
        public bool SettingsApplied;
        public string Warning = "";
    }

    /// <summary>
    /// 导入已解密的载荷 JSON。
    /// mergeStrategy: "overwrite" 已有账号（同 id）覆盖凭据与标签 /
    /// "skip" 已有账号跳过保留本机值；新账号两种策略都新增。
    /// 任务同 id 一律跳过（不打扰本机已有/在跑任务）。
    /// applySettings=false 时不动本机设置。设置里的保存目录在本机
    /// 不可用（授权根不同）时保留本机保存目录、其余设置照常导入，
    /// 并在 Warning 里说明。
    /// </summary>
    public BackupImportResult ImportBackupPayload(
        string payloadJson, string mergeStrategy, bool applySettings)
    {
        bool overwrite = !string.Equals(
            (mergeStrategy ?? "").Trim(), "skip", StringComparison.OrdinalIgnoreCase);
        JsonDocument doc;
        try { doc = JsonDocument.Parse(payloadJson); }
        catch { throw new ArgumentException("备份载荷已损坏"); }
        using (doc)
        {
            var root = doc.RootElement;
            int version = root.TryGetProperty("version", out var vEl)
                && vEl.ValueKind == JsonValueKind.Number
                && vEl.TryGetInt32(out int v) ? v : 0;
            if (version < 1 || version > SettingsBackup.CurrentVersion)
                throw new ArgumentException(
                    $"备份载荷版本 v{version} 不受支持，请升级应用后重试");

            var result = new BackupImportResult();

            // 设置先行：校验失败时账号/任务还没动，可整体报错；
            // 仅保存目录不可用时降级保留本机目录（见下）。
            GeZiSettings importedSettings = null;
            string importedProxyPassword = null;
            if (applySettings
                && root.TryGetProperty("settings", out var settingsEl)
                && settingsEl.ValueKind == JsonValueKind.Object)
            {
                importedSettings = JsonSerializer.Deserialize<GeZiSettings>(
                    settingsEl.GetRawText()) ?? new GeZiSettings();
                importedProxyPassword = importedSettings.ProxyPassword ?? "";
                importedSettings.ProxyPassword = "";
            }

            lock (_lock)
            {
                if (importedSettings != null)
                {
                    try
                    {
                        UpdateSettings(importedSettings, importedProxyPassword);
                        result.SettingsApplied = true;
                    }
                    catch (ArgumentException)
                    {
                        // 多半是保存目录的授权根在本机不存在：保留本机
                        // 保存目录重试一次，其余设置仍导入。
                        var retry = importedSettings.Clone();
                        retry.DownloadSubdir =
                            (_state.Settings ?? new GeZiSettings()).DownloadSubdir;
                        UpdateSettings(retry, importedProxyPassword);
                        result.SettingsApplied = true;
                        result.Warning =
                            "备份中的保存目录在本机不可用，已保留本机保存目录，其余设置已导入";
                    }
                }

                if (root.TryGetProperty("accounts", out var accountsEl)
                    && accountsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var aEl in accountsEl.EnumerateArray())
                    {
                        string id = BackupStr(aEl, "id");
                        if (!Enum.TryParse<PanKind>(BackupStr(aEl, "kind"), true, out var kind))
                        {
                            result.AccountsSkipped++;
                            continue;
                        }
                        var cred = new PanCredential();
                        if (aEl.TryGetProperty("credential", out var cEl)
                            && cEl.ValueKind == JsonValueKind.Object)
                        {
                            cred.QuarkCookie = BackupStr(cEl, "quarkCookie");
                            cred.UcCookie = BackupStr(cEl, "ucCookie");
                            cred.RefreshToken = BackupStr(cEl, "refreshToken");
                            cred.AccessToken = BackupStr(cEl, "accessToken");
                            cred.AliyunDeviceId = BackupStr(cEl, "aliyunDeviceId");
                            cred.AliyunDevicePrivateKey = BackupStr(cEl, "aliyunDevicePrivateKey");
                            cred.PanToken = BackupStr(cEl, "panToken");
                            cred.XunleiRefreshToken = BackupStr(cEl, "xunleiRefreshToken");
                            cred.CaptchaToken = BackupStr(cEl, "captchaToken");
                            cred.DeviceId = BackupStr(cEl, "deviceId");
                            cred.C139Cookie = BackupStr(cEl, "c139Cookie");
                            cred.Pan115Cookie = BackupStr(cEl, "pan115Cookie");
                            cred.TianyiCookie = BackupStr(cEl, "tianyiCookie");
                            cred.PikPakRefreshToken = BackupStr(cEl, "pikpakRefreshToken");
                            cred.PikPakDeviceId = BackupStr(cEl, "pikpakDeviceId");
                        }
                        if (!cred.HasAny)
                        {
                            result.AccountsSkipped++;
                            continue;
                        }
                        AccountRecord existing = null;
                        if (!string.IsNullOrEmpty(id))
                            foreach (var a in _state.Accounts)
                                if (a.Id == id) { existing = a; break; }
                        if (existing != null && !overwrite)
                        {
                            result.AccountsSkipped++;
                            continue;
                        }
                        if (existing == null)
                        {
                            existing = new AccountRecord
                            {
                                Id = string.IsNullOrEmpty(id)
                                    ? Guid.NewGuid().ToString("N") : id,
                            };
                            _state.Accounts.Add(existing);
                            result.AccountsAdded++;
                        }
                        else
                        {
                            result.AccountsOverwritten++;
                        }
                        existing.Kind = kind;
                        string label = BackupStr(aEl, "label");
                        existing.Label = string.IsNullOrWhiteSpace(label)
                            ? PanUrlParser.DisplayNameOf(kind) : label.Trim();
                        existing.FromCredential(cred);
                    }
                }

                _state.Jobs ??= new List<PersistedJob>();
                if (root.TryGetProperty("jobs", out var jobsEl)
                    && jobsEl.ValueKind == JsonValueKind.Array)
                {
                    var existingIds = new HashSet<string>();
                    foreach (var j in _state.Jobs) existingIds.Add(j.Id);
                    foreach (var jEl in jobsEl.EnumerateArray())
                    {
                        PersistedJob pj;
                        try
                        {
                            pj = JsonSerializer.Deserialize<PersistedJob>(
                                jEl.GetRawText());
                        }
                        catch { pj = null; }
                        if (pj == null || string.IsNullOrEmpty(pj.Id)
                            || existingIds.Contains(pj.Id))
                        {
                            result.JobsSkipped++;
                            continue;
                        }
                        // 载荷里是明文提取码/token，落盘前重新加密
                        pj.SetPasscode(pj.SharePasscode ?? "");
                        pj.SetFileToken(pj.FileToken ?? "");
                        pj.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        _state.Jobs.Add(pj);
                        existingIds.Add(pj.Id);
                        result.JobsAdded++;
                    }
                }

                TrimHistoryLocked();
                Save();
            }
            return result;
        }
    }

    private static string BackupStr(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var el)
            && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? "" : "";

    /// <summary>历史上限：只裁终态任务（最旧先删），未完成任务永不裁。</summary>
    private void TrimHistoryLocked()
    {
        _state.Jobs ??= new List<PersistedJob>();
        int limit = (_state.Settings ?? new GeZiSettings()).HistoryLimit;
        if (limit < 10) limit = 10;
        var finished = _state.Jobs.FindAll(j => j.IsFinished);
        if (finished.Count <= limit) return;
        finished.Sort((a, b) => a.CreatedAt.CompareTo(b.CreatedAt));
        var drop = new HashSet<string>();
        for (int i = 0; i < finished.Count - limit; i++)
            drop.Add(finished[i].Id);
        _state.Jobs.RemoveAll(j => drop.Contains(j.Id));
    }
}
