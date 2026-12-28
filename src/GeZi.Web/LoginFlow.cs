// GeZi Web — 内嵌登录成功后的保存 + 校验 + 凭据回写
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Providers;
using GeZi.Providers.Shared;

namespace GeZi.Web;

public sealed class LoginSaveResult
{
    public AccountRecord Record;
    public bool Validated;
    public string Nick = "";
    /// <summary>校验失败原因（中文，已脱敏）；成功为空。</summary>
    public string Error = "";
}

/// <summary>
/// 登录成功统一收尾：先加密落盘，再用 provider 校验一次。
/// 校验不是走过场 —— 阿里会因此触发 refresh_token 轮换与设备会话注册，
/// 迅雷会触发 captcha/device 回写；轮换后的凭据经 CredentialChanged
/// 立即回写（UpdateCredential），校验结束再补一次快照合并兜底。
/// 校验失败不删账号（凭据已保存，用户可重试或删除），如实返回原因。
/// </summary>
public static class LoginFlow
{
    public static async Task<LoginSaveResult> SaveAndValidateAsync(
        GeZiState state, PanKind kind, string label, PanCredential cred,
        PanCredential validateCred = null, PanCredential fallbackValidateCred = null)
    {
        var rec = state.UpsertAccount(kind, null, label, cred);
        WebLog.Instance.Info("account", $"内嵌登录保存账号 id={rec.Id} kind={kind}");

        var result = new LoginSaveResult { Record = rec };
        await ValidateIntoAsync(state, rec.Id, kind, label,
            validateCred ?? cred, result).ConfigureAwait(false);
        if (!result.Validated && fallbackValidateCred != null)
        {
            // 阿里：refresh_token 校验失败时用 access_token 再验一次，
            // 区分「refresh 不可用」与「整份登录态都不可用」。
            var retry = new LoginSaveResult { Record = rec };
            await ValidateIntoAsync(state, rec.Id, kind, label,
                fallbackValidateCred, retry).ConfigureAwait(false);
            if (retry.Validated)
            {
                retry.Error = "refresh_token 校验未通过，已用 access_token 登录"
                    + "（约 2 小时有效，过期后需重新扫码）";
                result = retry;
            }
        }
        result.Record = state.FindAccount(rec.Id) ?? result.Record;
        return result;
    }

    private static async Task ValidateIntoAsync(
        GeZiState state, string accountId, PanKind kind, string label,
        PanCredential validateCred, LoginSaveResult result)
    {
        var rec = state.FindAccount(accountId);
        var provider = PanProviderRegistry.Create(kind, validateCred);
        Action unsubscribe = CredentialSnapshot.SubscribeChanged(provider, () =>
        {
            try { state.UpdateCredential(accountId, CredentialSnapshot.FromProvider(provider)); }
            catch { /* 回写失败不打断校验；结束时还有一次快照合并兜底 */ }
        });
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var (ok, nick) = await provider.ValidateAsync(cts.Token).ConfigureAwait(false);
            // 兜底合并：事件没覆盖到的字段（设备 ID/私钥、轮换 token）在这里落盘
            state.UpdateCredential(accountId, CredentialSnapshot.FromProvider(provider));
            result.Validated = ok;
            result.Nick = nick ?? "";
            if (!ok)
            {
                string why = string.IsNullOrWhiteSpace(provider.LastError)
                    ? "登录态校验未通过" : provider.LastError;
                result.Error = WebLog.RedactExtra(why)
                    + "（账号凭据已保存，可稍后重试或删除后重新登录）";
            }
            else if (!string.IsNullOrWhiteSpace(nick))
            {
                // 昵称进备注，方便区分多账号；凭据用落盘后的最新值，避免覆盖轮换结果
                var fresh = state.FindAccount(accountId);
                if (fresh != null)
                {
                    string baseLabel = string.IsNullOrWhiteSpace(label)
                        ? PanUrlParser.DisplayNameOf(kind) : label.Trim();
                    result.Record = state.UpsertAccount(kind, accountId,
                        baseLabel + " · " + nick.Trim(), fresh.ToCredential());
                }
            }
        }
        catch (Exception ex)
        {
            try { state.UpdateCredential(accountId, CredentialSnapshot.FromProvider(provider)); }
            catch { }
            result.Validated = false;
            result.Error = WebLog.RedactExtra("登录态校验失败：" + ex.Message)
                + "（账号凭据已保存，可稍后重试或删除后重新登录）";
        }
        finally
        {
            unsubscribe();
            try { provider.Dispose(); } catch { }
        }
        result.Record = state.FindAccount(accountId) ?? rec ?? result.Record;
    }

    /// <summary>已有 PikPak 账号的设备指纹（账密登录复用，避免每次都当新设备触发风控）。</summary>
    public static string ExistingPikPakDeviceId(GeZiState state)
    {
        foreach (var rec in state.ListAccountRecords())
        {
            if (rec.Kind != PanKind.PikPak)
                continue;
            string deviceId = rec.ToCredential().PikPakDeviceId;
            if (!string.IsNullOrEmpty(deviceId))
                return deviceId;
        }
        return null;
    }

    /// <summary>已有同网盘账号的设备 ID（迅雷登录复用，避免每次都当新设备触发风控）。</summary>
    public static string ExistingDeviceId(GeZiState state, PanKind kind)
    {
        foreach (var rec in state.ListAccountRecords())
        {
            if (rec.Kind != kind)
                continue;
            string deviceId = rec.ToCredential().DeviceId;
            if (!string.IsNullOrEmpty(deviceId))
                return deviceId;
        }
        return null;
    }
}
