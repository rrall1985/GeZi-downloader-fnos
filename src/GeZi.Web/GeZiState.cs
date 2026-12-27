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
    public string CaptchaToken { get; set; } = "";
    public string DeviceId { get; set; } = "";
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
            CaptchaToken = SecretProtector.UnprotectField(CaptchaToken),
            DeviceId = DeviceId,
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
        CaptchaToken = SecretProtector.ProtectField(c.CaptchaToken ?? "");
        DeviceId = c.DeviceId ?? "";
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
            CaptchaToken = CaptchaToken,
            DeviceId = DeviceId,
            UpdatedAt = UpdatedAt,
        };
    }

    public object ToPublicDto()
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
        };
    }
}

public sealed class PersistedState
{
    public List<AccountRecord> Accounts { get; set; } = new();
}

public sealed class GeZiState
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly object _lock = new();
    private readonly string _path;
    private PersistedState _state = new();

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
            File.WriteAllText(tmp, JsonSerializer.Serialize(_state, JsonOpts));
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
}
