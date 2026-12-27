// GeZi 鸽子下载器 — 多网盘下载器 (Linux 版)
// Copyright (C) 2026  GeZi contributors
//
// 本程序是自由软件：你可以再分发和/或修改它，依据 GNU Affero 通用公共许可证
// 第 3 版（或更新版本）的条款，由自由软件基金会发布。
// 本程序基于「希望它有用」的目的分发，但不提供任何担保。
// 详见 <https://www.gnu.org/licenses/>。

using System;
using System.Collections.Generic;
using System.IO;

namespace GeZi.DownloadEngine.Storage;

/// <summary>物理磁盘介质类型。</summary>
public enum DiskMediaKind
{
    Unknown = 0,
    Hdd = 1,
    Ssd = 2,
}

/// <summary>
/// 探测目标磁盘是机械盘还是固态盘（Linux 版）。
/// <para>
/// Windows 版通过 IOCTL_STORAGE_QUERY_PROPERTY 问 seek penalty；Linux 下没有等价的
/// 统一按路径查询接口，这里按 /sys/block/*/queue/rotational 做保守推断：
/// 只有当所有已挂载物理盘一致时给出判定，否则返回 Unknown（调用方按保守参数处理）。
/// 与原版一致：落盘方式恒为共写（Shared）。
/// </para>
/// </summary>
public static class DiskMedia
{
    public static DiskMediaKind? Forced { get; set; }

    private static readonly object CacheLock = new object();
    private static readonly Dictionary<string, DiskMediaKind> Cache =
        new Dictionary<string, DiskMediaKind>(StringComparer.Ordinal);

    public static DiskMediaKind DetectForPath(string path)
    {
        if (Forced.HasValue) return Forced.Value;
        if (string.IsNullOrEmpty(path)) return DiskMediaKind.Unknown;

        // 非 Windows 上，Windows 风格路径（UNC \\server\share、//server/share、
        // 盘符 C:\... / C:/...）不是本机路径：Path.GetFullPath 会把它们当相对
        // 路径解析到当前目录所在的本机挂载点，误报本机介质。介质无从判定，
        // 直接 Unknown，调用方按 HDD 保守处理（TreatsAsHdd / AutoMode 顺序写）。
        if (!OperatingSystem.IsWindows() && IsWindowsStylePath(path))
            return DiskMediaKind.Unknown;

        try
        {
            string full = Path.GetFullPath(path);
            lock (CacheLock)
            {
                if (Cache.TryGetValue(full, out var hit))
                    return hit;
            }

            // 通过 /proc/mounts 找到最长的挂载点前缀，再看对应块设备的 rotational 标志。
            DiskMediaKind kind = DetectFromMounts(full);
            lock (CacheLock) Cache[full] = kind;
            return kind;
        }
        catch
        {
            return DiskMediaKind.Unknown;
        }
    }

    /// <summary>UNC 前缀（\\ 或 //）或盘符模式（^[A-Za-z]:[\\/]）。</summary>
    internal static bool IsWindowsStylePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 2) return false;
        if ((path[0] == '\\' && path[1] == '\\')
            || (path[0] == '/' && path[1] == '/'))
            return true;
        return path.Length >= 3
            && ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'))
            && path[1] == ':'
            && (path[2] == '\\' || path[2] == '/');
    }

    private static DiskMediaKind DetectFromMounts(string fullPath)
    {
        string bestMount = null;
        string bestDevice = null;

        foreach (string line in File.ReadLines("/proc/mounts"))
        {
            string[] f = line.Split(' ');
            if (f.Length < 3) continue;
            string mount = f[1].Replace("\\040", " ");
            if (!fullPath.StartsWith(mount, StringComparison.Ordinal)) continue;
            if (bestMount == null || mount.Length > bestMount.Length)
            {
                bestMount = mount;
                bestDevice = f[0];
            }
        }

        if (string.IsNullOrEmpty(bestDevice) || !bestDevice.StartsWith("/dev/", StringComparison.Ordinal))
            return DiskMediaKind.Unknown;

        // /dev/mapper/xxx、/dev/nvme0n1p1、/dev/sda1 等 → 取 /sys/block/<base>/queue/rotational
        string dev = Path.GetFileName(bestDevice);
        // 分区名去掉末尾数字（sda1 → sda，nvme0n1p3 → nvme0n1）
        string baseName = TrimPartition(dev);
        if (string.IsNullOrEmpty(baseName)) return DiskMediaKind.Unknown;

        string rotational = $"/sys/block/{baseName}/queue/rotational";
        if (File.Exists(rotational))
        {
            string val = File.ReadAllText(rotational).Trim();
            return val == "1" ? DiskMediaKind.Hdd : DiskMediaKind.Ssd;
        }
        return DiskMediaKind.Unknown;
    }

    private static string TrimPartition(string dev)
    {
        // nvme0n1p3 → nvme0n1；mmcblk0p2 → mmcblk0；sda1 → sda；dm-0 → dm-0
        int i = dev.Length - 1;
        while (i >= 0 && char.IsDigit(dev[i])) i--;
        if (i >= 0 && dev[i] == 'p' && i > 0 && char.IsDigit(dev[i - 1]))
            i--;
        return i + 1 < dev.Length ? dev.Substring(0, i + 1) : dev;
    }

    public static DiskMediaKind DetectForDrive(char drive) => Forced ?? DiskMediaKind.Unknown;

    public static bool TreatsAsHdd(string path) => DetectForPath(path) != DiskMediaKind.Ssd;

    public static bool IsUsbAttached(string path) => false;

    public static StorageMode StorageModeForPath(string path) => StorageMode.Shared;

    public static StorageMode AutoModeForPath(string path)
        => TreatsAsHdd(path) ? StorageMode.Sequential : StorageMode.Shared;

    public static StorageMode RecommendedModeForPath(string path) => AutoModeForPath(path);

    public static void ClearCache()
    {
        lock (CacheLock) Cache.Clear();
    }

    public static string Describe(DiskMediaKind kind)
    {
        switch (kind)
        {
            case DiskMediaKind.Hdd: return "机械硬盘";
            case DiskMediaKind.Ssd: return "固态硬盘";
            default: return "未知（保守策略）";
        }
    }

    public static bool TryConsumeFirstProbeForPath(string path, out char drive)
    {
        drive = '\0';
        return false;
    }
}
