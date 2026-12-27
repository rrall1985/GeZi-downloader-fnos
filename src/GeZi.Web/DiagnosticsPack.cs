// GeZi Web — 诊断包生成（脱敏 zip）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using GeZi.Core.Support;
using GeZi.Providers.Shared;

namespace GeZi.Web;

/// <summary>
/// 诊断包：version.txt / settings.json（DTO 脱敏版）/ logs.txt（最近日志，
/// 写入时已脱敏）/ tasks.json（任务摘要，不含 shareId/token/提取码）/
/// accounts.json（仅 kind/label/hasCredential）。
/// 🚨 绝不含凭据明文、直链、提取码——用户会把这个包发给别人求助。
/// </summary>
public static class DiagnosticsPack
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public static byte[] Build(string version, GeZiState state, DownloadManager mgr)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddText(zip, "version.txt", VersionText(version));
            AddText(zip, "settings.json",
                JsonSerializer.Serialize(state?.GetSettings().ToDto(), JsonOpts));
            AddText(zip, "logs.txt", LogsText());
            AddText(zip, "tasks.json",
                JsonSerializer.Serialize(TasksSummary(mgr), JsonOpts));
            AddText(zip, "accounts.json",
                JsonSerializer.Serialize(AccountsSummary(state), JsonOpts));
        }
        return ms.ToArray();
    }

    internal static string VersionText(string version)
    {
        var sb = new StringBuilder();
        sb.Append("鸽子下载 GeZi · 飞牛 fnOS 版 诊断包\n");
        sb.Append("版本: ").Append(version ?? "").Append('\n');
        sb.Append("生成时间: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append('\n');
        sb.Append("框架: ").Append(RuntimeInformation.FrameworkDescription).Append('\n');
        sb.Append("运行时: ").Append(Environment.Version).Append('\n');
        sb.Append("操作系统: ").Append(RuntimeInformation.OSDescription).Append('\n');
        sb.Append("架构: ").Append(RuntimeInformation.OSArchitecture)
            .Append(" / 进程 ").Append(RuntimeInformation.ProcessArchitecture).Append('\n');
        sb.Append("CPU 核数: ").Append(Environment.ProcessorCount).Append('\n');
        sb.Append("OpenSSL: ").Append(OpenSslTls.IsAvailable
            ? OpenSslTls.VersionString : "不可用").Append('\n');
        sb.Append("说明: 本包不含账号凭据、直链与提取码，可放心发送求助。\n");
        return sb.ToString();
    }

    internal static string LogsText()
    {
        var entries = WebLog.Instance.Recent(WebLog.Capacity);
        if (entries.Count == 0)
            return "（暂无日志）\n";
        var sb = new StringBuilder();
        foreach (var e in entries)
            sb.Append(e.ToLine()).Append('\n');
        return sb.ToString();
    }

    /// <summary>任务摘要：名称/状态/大小/进度/网盘/来源，不含 shareId/token/提取码。</summary>
    internal static List<object> TasksSummary(DownloadManager mgr)
    {
        if (mgr == null) return new List<object>();
        return mgr.ListJobSummaries();
    }

    /// <summary>账号摘要：仅 kind/label/hasCredential。</summary>
    internal static List<object> AccountsSummary(GeZiState state)
    {
        if (state == null) return new List<object>();
        return state.ListAccountRecords().Select(a => (object)new
        {
            kind = a.Kind.ToString(),
            kindName = PanUrlParser.DisplayNameOf(a.Kind),
            label = a.Label,
            hasCredential = a.ToCredential().HasAny,
        }).ToList();
    }

    private static void AddText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content ?? "");
    }
}
