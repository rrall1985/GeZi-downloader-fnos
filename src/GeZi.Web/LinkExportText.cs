// GeZi Web — 直链导出文本生成（纯函数）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Text;

namespace GeZi.Web;

/// <summary>一条可导出的直链（只有文件名/相对路径/直链，绝不含账号 Cookie/token）。</summary>
public sealed class LinkExportItem
{
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string RelativePath { get; set; } = "";
    public string Url { get; set; } = "";
}

/// <summary>
/// 直链导出文本生成（纯函数，无 I/O）。
/// 四种格式：txt（文件名 Tab 链接）/ urls（每行链接）/
/// curl（可执行 shell 脚本，单引号转义、-C - 断点续传、--create-dirs 保持目录）/
/// aria2（aria2c -i 输入文件格式，out=/dir= 保持目录结构）。
/// 文件头注释提醒直链会过期且属敏感信息。
/// 🚨 绝不写入账号 Cookie / token —— 与 GeZi.Application.LinkExporter 的
/// 区别正在于此：那份导出带 Cookie 给本机工具用，这份是要能发给别人/存档的。
/// </summary>
public static class LinkExportText
{
    /// <summary>format 是否受支持（txt/urls/curl/aria2，大小写不敏感）。</summary>
    public static bool IsSupported(string format)
    {
        switch ((format ?? "").Trim().ToLowerInvariant())
        {
            case "txt":
            case "urls":
            case "curl":
            case "aria2":
                return true;
            default:
                return false;
        }
    }

    /// <summary>导出文件名：gezi-links.txt / .sh（curl）/ .aria2。</summary>
    public static string FileNameFor(string format)
    {
        switch ((format ?? "").Trim().ToLowerInvariant())
        {
            case "curl":
                return "gezi-links.sh";
            case "aria2":
                return "gezi-links.aria2";
            default:
                return "gezi-links.txt";
        }
    }

    /// <summary>
    /// 生成导出文本。无 url 的条目跳过；未知格式抛 ArgumentException（中文）。
    /// </summary>
    public static string Build(string format, IList<LinkExportItem> items)
    {
        string fmt = (format ?? "").Trim().ToLowerInvariant();
        if (!IsSupported(fmt))
            throw new ArgumentException("导出格式只能是 txt / urls / curl / aria2");

        var usable = new List<LinkExportItem>();
        if (items != null)
            foreach (var it in items)
                if (it != null && !string.IsNullOrWhiteSpace(it.Url))
                    usable.Add(it);

        var sb = new StringBuilder();
        switch (fmt)
        {
            case "txt":
                AppendHeader(sb, "#");
                foreach (var it in usable)
                    sb.Append(DisplayName(it)).Append('\t').Append(it.Url.Trim()).Append('\n');
                break;

            case "urls":
                // urls 格式每行一个链接，部分工具会把 # 行当注释；
                // 为最大兼容只放一行注释头，其余纯链接。
                AppendHeader(sb, "#");
                foreach (var it in usable)
                    sb.Append(it.Url.Trim()).Append('\n');
                break;

            case "curl":
                sb.Append("#!/bin/sh\n");
                AppendHeader(sb, "#");
                sb.Append("# 用法：sh gezi-links.sh（在目标目录执行；-C - 支持断点续传）\n");
                sb.Append("set -u\n");
                foreach (var it in usable)
                {
                    string rel = SafeRelativePath(it);
                    sb.Append("curl -L -C - --create-dirs -o ")
                        .Append(ShellQuote(rel))
                        .Append(' ')
                        .Append(ShellQuote(it.Url.Trim()))
                        .Append('\n');
                }
                break;

            case "aria2":
                AppendHeader(sb, "#");
                sb.Append("# 用法：aria2c -i gezi-links.aria2（在目标目录执行）\n");
                foreach (var it in usable)
                {
                    string rel = SafeRelativePath(it);
                    string dir = DirOf(rel);
                    string name = NameOf(rel);
                    sb.Append(it.Url.Trim()).Append('\n');
                    if (dir.Length > 0)
                        sb.Append("  dir=").Append(dir).Append('\n');
                    sb.Append("  out=").Append(name).Append('\n');
                }
                break;
        }
        return sb.ToString();
    }

    private static void AppendHeader(StringBuilder sb, string comment)
    {
        sb.Append(comment).Append(" 鸽子下载 GeZi 直链导出（")
            .Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append("）\n");
        sb.Append(comment)
            .Append(" 注意：直链有效期有限（通常数小时内），过期后需重新取链；")
            .Append("直链含签名，属敏感信息，请勿公开分享。\n");
        sb.Append(comment)
            .Append(" 本文件不含账号 Cookie；部分网盘（如夸克）直链在外部工具中")
            .Append("可能因缺少 Cookie 而无法下载。\n");
    }

    private static string DisplayName(LinkExportItem it)
    {
        if (!string.IsNullOrWhiteSpace(it.RelativePath))
            return it.RelativePath.Trim();
        return string.IsNullOrWhiteSpace(it.Name) ? "download" : it.Name.Trim();
    }

    /// <summary>
    /// 安全相对路径：统一 "/" 分隔，丢弃空段与 "." / ".." 段（防穿越），
    /// 无可用路径时回退文件名，再回退 "download"。
    /// </summary>
    public static string SafeRelativePath(LinkExportItem it)
    {
        string raw = !string.IsNullOrWhiteSpace(it?.RelativePath)
            ? it.RelativePath
            : it?.Name ?? "";
        var segs = new List<string>();
        foreach (string seg in raw.Replace('\\', '/').Split('/'))
        {
            string s = seg.Trim();
            if (s.Length == 0 || s == "." || s == "..") continue;
            segs.Add(s);
        }
        return segs.Count > 0 ? string.Join("/", segs) : "download";
    }

    private static string DirOf(string rel)
    {
        int i = rel.LastIndexOf('/');
        return i > 0 ? rel.Substring(0, i) : "";
    }

    private static string NameOf(string rel)
    {
        int i = rel.LastIndexOf('/');
        return i >= 0 && i < rel.Length - 1 ? rel.Substring(i + 1) : rel;
    }

    /// <summary>POSIX shell 单引号转义：' → '\''（关引号、转义单引号、开引号）。</summary>
    public static string ShellQuote(string value)
    {
        string v = value ?? "";
        return "'" + v.Replace("'", "'\\''") + "'";
    }
}
