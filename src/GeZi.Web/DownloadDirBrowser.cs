// GeZi Web — 鸽子下载 Linux / 飞牛 fnOS 版
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace GeZi.Web;

/// <summary>
/// 设置页「保存目录」目录浏览/新建的纯逻辑（Program.cs 端点只做入参转发）。
/// 安全模型：一切路径以相对子路径表达（根 = ""），锁在下载根内：
/// 拒绝绝对路径、反斜杠、控制字符、"." / ".." 段；解析时逐段跟随
/// 符号链接并校验真实路径仍在下载根真实路径之下（防符号链接逃逸），
/// 与任务文件预览 TryResolveJobPath 同一防护口径。下载根本身是符号
/// 链接时（容器挂载常见）先解析根的真实路径再做前缀校验。
/// 错误一律抛中文 ArgumentException，由端点 ApiError 统一回 400。
/// </summary>
public static class DownloadDirBrowser
{
    /// <summary>单级子目录列举上限，超出截断并置 truncated。</summary>
    public const int MaxEntries = 1000;

    /// <summary>新建文件夹名称最大字符数（另校验 UTF-8 字节数 ≤ 255）。</summary>
    public const int MaxFolderNameLength = 128;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// 归一化相对子路径：null/空白 → ""（下载根）；去掉首尾空白与末尾 '/'。
    /// 绝对路径（以 '/' 开头、盘符）、反斜杠、控制字符、空段（"//"）、
    /// "." / ".." 段一律拒绝——浏览接口只接受根内相对路径。
    /// </summary>
    public static string NormalizeRelative(string input)
    {
        string s = (input ?? "").Trim();
        if (s.Length == 0) return "";
        if (s.Any(char.IsControl))
            throw new ArgumentException("目录路径不合法：不能包含控制字符");
        if (s.Contains('\\'))
            throw new ArgumentException("目录路径不合法：请使用正斜杠 / 分隔，不要用反斜杠");
        if (s.StartsWith("/", StringComparison.Ordinal)
            || (s.Length >= 2 && char.IsLetter(s[0]) && s[1] == ':'))
            throw new ArgumentException("目录路径不合法：只能选择下载目录内的相对路径，不能填绝对路径");
        s = s.TrimEnd('/');
        if (s.Length == 0) return "";
        foreach (string seg in s.Split('/'))
        {
            if (seg.Length == 0)
                throw new ArgumentException("目录路径不合法：不能包含连续的斜杠");
            if (seg == "." || seg == "..")
                throw new ArgumentException("禁止访问下载目录之外的路径");
        }
        return s;
    }

    /// <summary>
    /// 新建文件夹名称校验，返回去首尾空白后的名称。
    /// 禁：空、路径分隔符、"." / ".."、控制字符、Windows/SMB 非法字符
    /// &lt; &gt; : " | ? *、尾随点/空格、保留名（CON/PRN/AUX/NUL/COMn/LPTn，
    /// 含带扩展名形态）、过长（&gt;128 字符或 UTF-8 &gt;255 字节）。
    /// </summary>
    public static string ValidateFolderName(string input)
    {
        string name = (input ?? "").Trim();
        if (name.Length == 0)
            throw new ArgumentException("请输入文件夹名称");
        if (name == "." || name == "..")
            throw new ArgumentException("文件夹名称不能是 . 或 ..");
        if (name.Length > MaxFolderNameLength
            || Encoding.UTF8.GetByteCount(name) > 255)
            throw new ArgumentException($"文件夹名称太长（最多 {MaxFolderNameLength} 个字符）");
        if (name.Any(char.IsControl))
            throw new ArgumentException("文件夹名称不能包含控制字符");
        if (name.IndexOfAny(new[] { '/', '\\', '<', '>', ':', '"', '|', '?', '*' }) >= 0)
            throw new ArgumentException("文件夹名称不能包含 / \\ < > : \" | ? * 等字符");
        if (name.EndsWith(".", StringComparison.Ordinal)
            || name.EndsWith(" ", StringComparison.Ordinal))
            throw new ArgumentException("文件夹名称不能以点或空格结尾");
        string stem = name.Split('.')[0];
        if (ReservedNames.Contains(stem))
            throw new ArgumentException($"「{stem}」是系统保留名，不能用作文件夹名称");
        return name;
    }

    /// <summary>path 是否等于 root 或位于 root 之下（按目录分隔符边界比对）。</summary>
    public static bool IsUnderRoot(string root, string path)
    {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path)) return false;
        string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        string p = Path.GetFullPath(path);
        return p == r
            || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>
    /// 把相对子路径解析为下载根内的真实绝对路径。
    /// 逐段拼接并跟随符号链接：任一段的真实目标逃出下载根真实路径即拒绝。
    /// 尚不存在的尾段只做词法拼接（新建文件夹的父目录必须已存在，
    /// 由调用方另行校验）。返回路径可能与词法拼接不同（链接在根内跳转时）。
    /// </summary>
    public static string ResolveUnderRoot(string root, string relative)
    {
        string rel = NormalizeRelative(relative);
        string rootFull = Path.GetFullPath(root);
        string realRoot = ResolveFinalTarget(rootFull);
        string current = realRoot;
        if (rel.Length == 0) return current;
        foreach (string seg in rel.Split('/'))
        {
            current = Path.Combine(current, seg);
            if (IsSymlink(current))
            {
                string target = ResolveFinalTarget(current);
                if (target.Length == 0 || !IsUnderRoot(realRoot, target))
                    throw new ArgumentException("禁止访问下载目录之外的路径");
                current = target;
            }
            else if (!IsUnderRoot(realRoot, current))
            {
                // 词法兜底：段名已校验无 ..，理论上不会触发
                throw new ArgumentException("禁止访问下载目录之外的路径");
            }
        }
        return current;
    }

    private static bool IsSymlink(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget != null; }
        catch { return false; }
    }

    /// <summary>路径的真实位置（跟随符号链接）；断链/异常返回 ""。</summary>
    public static string RealPath(string path) => ResolveFinalTarget(path);

    /// <summary>解析符号链接的最终目标；非链接返回自身全路径，断链返回 ""。</summary>
    private static string ResolveFinalTarget(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            if (info.LinkTarget == null) return Path.GetFullPath(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            return target == null ? "" : Path.GetFullPath(target.FullName);
        }
        catch { return ""; }
    }

    /// <summary>
    /// 目录是否可写（启发式）：Unix 看权限位任一写位（容器内进程属主
    /// 与共享目录属主未必一致，只作界面提示）；非 Unix 或读取失败按可写。
    /// </summary>
    public static bool IsWritable(string path)
    {
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserWrite
                | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0;
        }
        catch { return false; }
    }

    /// <summary>宿主视图路径：显示根 + 相对子路径（正斜杠拼接）。</summary>
    public static string DisplayPath(string displayRoot, string relative)
    {
        string rel = NormalizeRelative(relative);
        string root = (displayRoot ?? "").TrimEnd('/');
        if (root.Length == 0) root = "/";
        return rel.Length == 0 ? root : root.TrimEnd('/') + "/" + rel;
    }

    /// <summary>面包屑段：首段为当前根（path=""），其后逐级累积。</summary>
    public static List<object> Breadcrumbs(string relative, string rootName = "下载目录")
    {
        string rel = NormalizeRelative(relative);
        var crumbs = new List<object>
            { new { name = string.IsNullOrEmpty(rootName) ? "下载目录" : rootName, path = "" } };
        if (rel.Length == 0) return crumbs;
        string acc = "";
        foreach (string seg in rel.Split('/'))
        {
            acc = acc.Length == 0 ? seg : acc + "/" + seg;
            crumbs.Add(new { name = seg, path = acc });
        }
        return crumbs;
    }

    /// <summary>上级相对路径；根目录返回 null。</summary>
    public static string ParentOf(string relative)
    {
        string rel = NormalizeRelative(relative);
        if (rel.Length == 0) return null;
        int idx = rel.LastIndexOf('/');
        return idx < 0 ? "" : rel.Substring(0, idx);
    }

    /// <summary>
    /// 列出相对路径下一级子目录（只列目录，不列文件）。
    /// 指向根外的符号链接目录仍列出但 accessible=false（前端置灰，
    /// 强行进入会被 ResolveUnderRoot 拒绝）；断链同样不可进入。
    /// </summary>
    public static Dictionary<string, object> Browse(
        string root, string displayRoot, string relative, string rootName = "下载目录")
    {
        string rel = NormalizeRelative(relative);
        string full = ResolveUnderRoot(root, rel);
        if (!Directory.Exists(full))
            throw new ArgumentException(rel.Length == 0
                ? "下载目录不存在或不可用"
                : $"目录不存在：{rel}");
        string realRoot = ResolveFinalTarget(Path.GetFullPath(root));

        string[] dirs;
        try { dirs = Directory.GetDirectories(full); }
        catch (UnauthorizedAccessException)
        {
            throw new ArgumentException("没有权限读取该目录");
        }
        catch (IOException)
        {
            throw new ArgumentException("读取目录失败，请重试");
        }

        var entries = new List<object>();
        foreach (string dir in dirs
            .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase)
            .Take(MaxEntries))
        {
            string name = Path.GetFileName(dir);
            string childRel = rel.Length == 0 ? name : rel + "/" + name;
            bool isLink = IsSymlink(dir);
            bool accessible = true;
            if (isLink)
            {
                string target = ResolveFinalTarget(dir);
                accessible = target.Length > 0
                    && IsUnderRoot(realRoot, target)
                    && Directory.Exists(target);
            }
            entries.Add(new
            {
                name,
                path = childRel,
                writable = accessible && IsWritable(dir),
                isSymlink = isLink,
                accessible,
            });
        }

        return new Dictionary<string, object>
        {
            ["ok"] = true,
            ["path"] = rel,
            ["parent"] = ParentOf(rel),
            ["breadcrumbs"] = Breadcrumbs(rel, rootName),
            ["displayPath"] = DisplayPath(displayRoot, rel),
            ["writable"] = IsWritable(full),
            ["truncated"] = dirs.Length > MaxEntries,
            ["entries"] = entries,
        };
    }

    /// <summary>
    /// 在相对父目录下新建子文件夹。父目录必须已存在且在根内；
    /// 同名目录/文件/链接已存在时中文报错；建后复验真实路径仍在根内。
    /// </summary>
    public static Dictionary<string, object> CreateFolder(string root, string displayRoot,
        string parentRelative, string nameInput)
    {
        string parentRel = NormalizeRelative(parentRelative);
        string name = ValidateFolderName(nameInput);
        string parentFull = ResolveUnderRoot(root, parentRel);
        if (!Directory.Exists(parentFull))
            throw new ArgumentException(parentRel.Length == 0
                ? "下载目录不存在或不可用"
                : $"父目录不存在：{parentRel}");

        string target = Path.Combine(parentFull, name);
        if (Directory.Exists(target) || File.Exists(target) || IsSymlink(target))
            throw new ArgumentException($"已存在同名的文件或文件夹：{name}");

        try { Directory.CreateDirectory(target); }
        catch (UnauthorizedAccessException)
        {
            throw new ArgumentException("没有权限在该目录新建文件夹");
        }
        catch (IOException)
        {
            throw new ArgumentException("新建文件夹失败，请重试");
        }

        string childRel = parentRel.Length == 0 ? name : parentRel + "/" + name;
        // 建后复验：防并发把目标换成指向根外的链接
        ResolveUnderRoot(root, childRel);
        return new Dictionary<string, object>
        {
            ["ok"] = true,
            ["name"] = name,
            ["path"] = childRel,
            ["parent"] = parentRel,
            ["displayPath"] = DisplayPath(displayRoot, childRel),
        };
    }
}
