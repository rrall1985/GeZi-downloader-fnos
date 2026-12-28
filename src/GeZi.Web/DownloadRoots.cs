// GeZi Web — 鸽子下载 Linux / 飞牛 fnOS 版
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GeZi.Web;

/// <summary>一个可保存的根目录：默认下载根或用户授权的 NAS 目录。</summary>
public sealed class DownloadRootInfo
{
    public string Id { get; set; } = "";
    /// <summary>容器内挂载路径（默认根 /downloads，授权根 /mnt/gezi-auth/&lt;id&gt;）。</summary>
    public string ContainerPath { get; set; } = "";
    /// <summary>NAS 宿主机视角路径，仅用于界面显示与手填路径匹配。</summary>
    public string DisplayPath { get; set; } = "";
    /// <summary>界面短名称（默认根「默认下载目录」，授权根取宿主路径末段）。</summary>
    public string Label { get; set; } = "";
    public bool IsDefault { get; set; }

    public object ToDto() => new
    {
        id = Id,
        label = Label,
        displayPath = DisplayPath,
        isDefault = IsDefault,
    };
}

/// <summary>
/// 多根保存目录（0.0.7）：默认下载根 + fnOS「访问权限」授权目录。
///
/// 授权目录由生命周期回调脚本读 TRIM_DATA_ACCESSIBLE_PATHS 后生成
/// compose 挂载（宿主目录 → 容器 /mnt/gezi-auth/&lt;id&gt;，id 为宿主路径
/// sha256 前 8 位）并注入环境变量 GEZI_AUTHORIZED_ROOTS_JSON
/// （[{"id":"…","host":"/vol2/…"}]）。本类只认容器内实际存在的挂载点，
/// 环境变量里有、容器里没挂上的根不出现在列表里（避免选了写不进去）。
///
/// 设置 DownloadSubdir / 任务 DestDir 的存储格式：
///   旧格式 "电影/2026"          → 默认根内相对路径（完全兼容）
///   新格式 "@&lt;rootId&gt;/电影"   → 指定根内相对路径；"@&lt;rootId&gt;" = 该根根目录
///   "@default/电影" 等价于旧格式，归一化时省略前缀。
/// 另外接受手填/回填的 NAS 显示路径（"/vol2/电影库/电影"）：与某个根的
/// DisplayPath 前缀匹配（最长前缀优先）时映射到该根，保存时归一化回
/// 存储格式。未匹配任何根的绝对路径按旧行为剥掉前导 '/' 当默认根相对路径。
///
/// 解析一律锁在对应根内：复用 DownloadDirBrowser.ResolveUnderRoot 的
/// 穿越/符号链接逃逸防护。根不存在（取消授权/未挂载）抛中文
/// ArgumentException 引导用户重新选择，不静默回退默认根（避免下错盘）。
/// </summary>
public static class DownloadRoots
{
    public const string DefaultId = "default";
    public const string AuthorizedContainerBase = "/mnt/gezi-auth";

    /// <summary>无授权目录时给前端的引导文案（浏览接口 authorizedHint）。</summary>
    public const string AuthorizedHint =
        "想保存到其他目录：飞牛应用中心→鸽子下载→应用设置→访问权限，"
        + "授权文件夹（读写）后稍等片刻（应用会自动重建容器使授权生效），再回来选择";

    /// <summary>
    /// 根列表：默认根恒在首位；其后是 GEZI_AUTHORIZED_ROOTS_JSON 中
    /// 容器挂载点实际存在的授权根（按 JSON 顺序）。每次调用现读环境
    /// 变量与文件系统，授权增减在容器重启后自然生效。
    /// </summary>
    public static List<DownloadRootInfo> GetRoots(
        string defaultContainerPath, string defaultDisplayPath)
        => GetRoots(defaultContainerPath, defaultDisplayPath,
            Environment.GetEnvironmentVariable("GEZI_AUTHORIZED_ROOTS_JSON"),
            Directory.Exists);

    /// <summary>GetRoots 的可测版本：JSON 与存在性判定可注入。</summary>
    public static List<DownloadRootInfo> GetRoots(
        string defaultContainerPath, string defaultDisplayPath,
        string authorizedJson, Func<string, bool> containerExists)
    {
        var roots = new List<DownloadRootInfo>
        {
            new()
            {
                Id = DefaultId,
                ContainerPath = Path.GetFullPath(defaultContainerPath),
                DisplayPath = TrimDisplay(defaultDisplayPath)
                    is { Length: > 0 } d ? d : Path.GetFullPath(defaultContainerPath),
                Label = "默认下载目录",
                IsDefault = true,
            },
        };
        foreach (var (id, host, container) in ParseAuthorizedJson(authorizedJson))
        {
            if (containerExists != null && !containerExists(container))
                continue;
            roots.Add(new DownloadRootInfo
            {
                Id = id,
                ContainerPath = container,
                DisplayPath = host,
                Label = LabelOf(host),
                IsDefault = false,
            });
        }
        return roots;
    }

    /// <summary>
    /// 解析 GEZI_AUTHORIZED_ROOTS_JSON：[{"id","host","container"?}]。
    /// container 缺省为 /mnt/gezi-auth/&lt;id&gt;（回调脚本只写 id/host；
    /// container 覆盖仅供本地/真机冒烟模拟挂载点）。坏 JSON、非法 id、
    /// 非绝对 host、重复 id/host 一律跳过该条，不拖垮整个列表。
    /// </summary>
    public static List<(string Id, string Host, string Container)>
        ParseAuthorizedJson(string json)
    {
        var result = new List<(string, string, string)>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenHosts = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string id = GetJsonStr(el, "id").Trim();
                string host = TrimDisplay(GetJsonStr(el, "host"));
                string container = GetJsonStr(el, "container").Trim();
                if (!IsValidRootId(id) || id == DefaultId) continue;
                if (host.Length == 0 || !host.StartsWith("/", StringComparison.Ordinal))
                    continue;
                if (host.Any(char.IsControl)) continue;
                if (container.Length == 0)
                    container = AuthorizedContainerBase + "/" + id;
                if (!container.StartsWith("/", StringComparison.Ordinal)
                    || container.Any(char.IsControl)
                    || container.Contains(".."))
                    continue;
                if (!seenIds.Add(id) || !seenHosts.Add(host)) continue;
                result.Add((id, host, Path.GetFullPath(container)));
            }
        }
        catch (JsonException) { /* 环境变量损坏时只剩默认根，不崩溃 */ }
        return result;
    }

    /// <summary>rootId 合法字符集：字母/数字/下划线/连字符，1~64 位。</summary>
    public static bool IsValidRootId(string id)
        => !string.IsNullOrEmpty(id) && id.Length <= 64
            && id.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-');

    /// <summary>
    /// 拆存储格式为 (rootId, 相对路径)：空/旧相对路径 → 默认根；
    /// "@id" / "@id/相对" → 指定根。相对部分原样返回（未归一化），
    /// 由 CleanRelative / ResolveUnderRoot 继续校验。
    /// 注意：默认根下字面名为 "@xxx" 的旧文件夹会被当作根引用，
    /// 若该 id 不存在将报错引导重选（0.0.7 起 "@" 前缀保留给根引用）。
    /// </summary>
    public static (string RootId, string Relative) ParseStoredPath(string stored)
    {
        string s = (stored ?? "").Trim();
        if (s.Length == 0) return (DefaultId, "");
        if (s.Any(char.IsControl))
            throw new ArgumentException("保存目录不合法：不能包含控制字符");
        if (s.Contains('\\'))
            throw new ArgumentException("保存目录不合法：请使用正斜杠 / 分隔，不要用反斜杠");
        // 旧行为兼容：前导 '/' 剥掉后按相对路径处理（显示路径的匹配在
        // ResolveStoredPath/NormalizeStoredPath 里先于此处完成）
        s = s.TrimStart('/');
        if (s.Length == 0) return (DefaultId, "");
        if (s[0] != '@') return (DefaultId, s);
        int slash = s.IndexOf('/');
        string id = slash < 0 ? s.Substring(1) : s.Substring(1, slash - 1);
        string rel = slash < 0 ? "" : s.Substring(slash + 1);
        if (!IsValidRootId(id))
            throw new ArgumentException(
                "保存目录不合法：@ 后应为目录标识，请通过「浏览…」重新选择保存目录");
        return (id, rel);
    }

    /// <summary>组装存储格式：默认根省略前缀，授权根 "@id" 或 "@id/相对"。</summary>
    public static string FormatStoredPath(string rootId, string relative)
    {
        string rel = (relative ?? "").Trim().Trim('/');
        if (string.IsNullOrEmpty(rootId) || rootId == DefaultId) return rel;
        return rel.Length == 0 ? "@" + rootId : "@" + rootId + "/" + rel;
    }

    /// <summary>
    /// 相对路径清洗（设置保存口径）：去掉空段与 "." 段（a/./b、a//b → a/b，
    /// 与旧设置归一化一致）；".." 段一律拒绝。
    /// </summary>
    public static string CleanRelative(string relative)
    {
        string s = (relative ?? "").Trim().Trim('/');
        if (s.Length == 0) return "";
        var segs = new List<string>();
        foreach (string seg in s.Split('/'))
        {
            if (seg.Length == 0 || seg == ".") continue;
            if (seg == "..")
                throw new ArgumentException("禁止访问保存目录之外的路径");
            segs.Add(seg);
        }
        return string.Join("/", segs);
    }

    /// <summary>
    /// 把用户输入（存储格式 / 旧相对路径 / NAS 显示路径）归一化为
    /// (rootId, 清洗后相对路径)。显示路径按根 DisplayPath 最长前缀匹配；
    /// 未匹配的绝对路径回退 ParseStoredPath 的旧行为。
    /// </summary>
    public static (string RootId, string Relative) NormalizeInput(
        string input, IReadOnlyList<DownloadRootInfo> roots)
    {
        string s = (input ?? "").Trim();
        if (s.Any(char.IsControl))
            throw new ArgumentException("保存目录不合法：不能包含控制字符");
        if (s.Contains('\\'))
            throw new ArgumentException("保存目录不合法：请使用正斜杠 / 分隔，不要用反斜杠");
        if (s.StartsWith("/", StringComparison.Ordinal) && roots != null)
        {
            DownloadRootInfo best = null;
            string bestRel = null;
            foreach (var root in roots)
            {
                string display = TrimDisplay(root.DisplayPath);
                if (display.Length == 0) continue;
                string rel = null;
                if (s == display) rel = "";
                else if (s.StartsWith(display + "/", StringComparison.Ordinal))
                    rel = s.Substring(display.Length + 1);
                if (rel != null
                    && (best == null || display.Length > TrimDisplay(best.DisplayPath).Length))
                {
                    best = root;
                    bestRel = rel;
                }
            }
            if (best != null)
                return (best.Id, CleanRelative(bestRel));
        }
        var (rootId, relative) = ParseStoredPath(s);
        return (rootId, CleanRelative(relative));
    }

    /// <summary>根目录列表视图的特殊 root id（浏览接口 root=__roots）。</summary>
    public const string RootListId = "__roots";

    /// <summary>
    /// 地址栏输入解析（0.0.8，严格口径，不同于设置的旧兼容归一化）：
    /// NAS 完整路径必须落在某个已授权根的显示路径之下，未匹配一律拒绝
    /// 并引导授权（不再剥掉前导 '/' 当相对路径）；"@id/相对" 校验根存在；
    /// 相对子目录按当前所在根解释（currentRootId 无效时回默认根）；
    /// 空输入 = 当前根根目录。穿越段由 CleanRelative 拒绝。
    /// </summary>
    public static (string RootId, string Relative) ResolveAddressInput(
        string input, IReadOnlyList<DownloadRootInfo> roots,
        string currentRootId = null)
    {
        string s = (input ?? "").Trim();
        if (s.Any(char.IsControl))
            throw new ArgumentException("目录路径不合法：不能包含控制字符");
        if (s.Contains('\\'))
            throw new ArgumentException(
                "目录路径不合法：请使用正斜杠 / 分隔，不要用反斜杠");
        string current = Find(roots, currentRootId)?.Id ?? DefaultId;
        if (s.Length == 0) return (current, "");
        if (s.StartsWith("/", StringComparison.Ordinal))
        {
            DownloadRootInfo best = null;
            string bestRel = null;
            foreach (var root in roots ?? Array.Empty<DownloadRootInfo>())
            {
                string display = TrimDisplay(root.DisplayPath);
                if (display.Length == 0) continue;
                string rel = null;
                if (s == display) rel = "";
                else if (s.StartsWith(display + "/", StringComparison.Ordinal))
                    rel = s.Substring(display.Length + 1);
                if (rel != null && (best == null
                    || display.Length > TrimDisplay(best.DisplayPath).Length))
                {
                    best = root;
                    bestRel = rel;
                }
            }
            if (best == null)
                throw new ArgumentException(
                    $"该目录未授权给本应用，不能选择：{s}。" + AuthorizedHint);
            return (best.Id, CleanRelative(bestRel));
        }
        if (s[0] == '@')
        {
            var (rootId, relative) = ParseStoredPath(s);
            if (Find(roots, rootId) == null) throw RootUnavailable(rootId);
            return (rootId, CleanRelative(relative));
        }
        return (current, CleanRelative(s));
    }

    /// <summary>
    /// 根目录列表视图 DTO（选择器在任一根层「返回上一层」到达）：
    /// entries 为全部可保存根，前端点击进入对应根；isRootList 标识，
    /// 此视图不可直接确认选择（须先进入某个根）。
    /// </summary>
    public static Dictionary<string, object> RootListDto(
        IReadOnlyList<DownloadRootInfo> roots)
    {
        bool hasAuthorized = roots.Any(r => !r.IsDefault);
        return new Dictionary<string, object>
        {
            ["ok"] = true,
            ["isRootList"] = true,
            ["rootId"] = RootListId,
            ["root"] = null,
            ["roots"] = roots.Select(r => r.ToDto()).ToList(),
            ["hasAuthorizedRoots"] = hasAuthorized,
            ["authorizedHint"] = hasAuthorized ? "" : AuthorizedHint,
            ["path"] = "",
            ["parent"] = null,
            ["breadcrumbs"] = new List<object>
                { new { name = "全部目录", path = "" } },
            ["displayPath"] = "全部可保存目录",
            ["storedPath"] = "",
            ["writable"] = false,
            ["truncated"] = false,
            ["entries"] = roots.Select(r => (object)new
            {
                name = r.IsDefault ? "默认下载目录" : r.Label,
                path = "",
                rootId = r.Id,
                displayPath = r.DisplayPath,
                isDefault = r.IsDefault,
                writable = true,
                isSymlink = false,
                accessible = true,
            }).ToList(),
        };
    }

    /// <summary>按 id 找根；找不到返回 null。</summary>
    public static DownloadRootInfo Find(
        IReadOnlyList<DownloadRootInfo> roots, string rootId)
        => roots?.FirstOrDefault(r => r.Id == rootId);

    /// <summary>根不可用时的统一中文报错（取消授权/未挂载/旧 @id 失效）。</summary>
    public static ArgumentException RootUnavailable(string rootId)
        => new($"所选保存目录当前不可用（授权可能已取消或尚未自动生效），"
            + "请在设置中通过「浏览…」重新选择保存目录");

    /// <summary>
    /// 解析存储格式/显示路径为容器内真实绝对路径，锁在对应根内
    /// （穿越与符号链接逃逸由 DownloadDirBrowser.ResolveUnderRoot 拒绝）。
    /// 尚不存在的尾段只做词法拼接，下载建任务时再建目录。
    /// </summary>
    public static string ResolveStoredPath(
        string stored, IReadOnlyList<DownloadRootInfo> roots)
    {
        var (rootId, relative) = NormalizeInput(stored, roots);
        var root = Find(roots, rootId) ?? throw RootUnavailable(rootId);
        return DownloadDirBrowser.ResolveUnderRoot(root.ContainerPath, relative);
    }

    /// <summary>
    /// 存储格式 → NAS 显示路径；空存储值（默认根）返回空串（设置输入框
    /// 留空语义不变）；根已不可用时原样返回存储值。
    /// </summary>
    public static string ToDisplayStoredPath(
        string stored, IReadOnlyList<DownloadRootInfo> roots)
    {
        if (string.IsNullOrWhiteSpace(stored)) return "";
        try
        {
            var (rootId, relative) = NormalizeInput(stored, roots);
            var root = Find(roots, rootId);
            if (root == null) return (stored ?? "").Trim();
            return DownloadDirBrowser.DisplayPath(root.DisplayPath, relative);
        }
        catch (ArgumentException) { return (stored ?? "").Trim(); }
    }

    /// <summary>
    /// 容器内绝对路径 → NAS 显示路径：按各根容器路径（含符号链接真实
    /// 路径）最长前缀匹配换宿主前缀；不属于任何根时原样返回。
    /// </summary>
    public static string ToDisplayContainerPath(
        string containerPath, IReadOnlyList<DownloadRootInfo> roots)
    {
        if (string.IsNullOrEmpty(containerPath) || roots == null)
            return containerPath ?? "";
        string full = Path.GetFullPath(containerPath);
        DownloadRootInfo best = null;
        string bestPrefix = null;
        foreach (var root in roots)
        {
            foreach (string prefix in new[]
            {
                Path.GetFullPath(root.ContainerPath),
                DownloadDirBrowser.RealPath(root.ContainerPath),
            })
            {
                if (string.IsNullOrEmpty(prefix)) continue;
                string p = prefix.TrimEnd(Path.DirectorySeparatorChar);
                if ((full == p || full.StartsWith(
                        p + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    && (bestPrefix == null || p.Length > bestPrefix.Length))
                {
                    best = root;
                    bestPrefix = p;
                }
            }
        }
        if (best == null) return containerPath;
        string display = TrimDisplay(best.DisplayPath);
        return display + full.Substring(bestPrefix.Length)
            .Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>浏览接口的根相关字段（roots/currentRoot/hint/storedPath）。</summary>
    public static void AddRootFields(
        Dictionary<string, object> dto,
        IReadOnlyList<DownloadRootInfo> roots,
        DownloadRootInfo current, string relative)
    {
        bool hasAuthorized = roots.Any(r => !r.IsDefault);
        dto["isRootList"] = false;
        dto["rootId"] = current.Id;
        dto["root"] = current.ToDto();
        dto["roots"] = roots.Select(r => r.ToDto()).ToList();
        dto["hasAuthorizedRoots"] = hasAuthorized;
        dto["authorizedHint"] = hasAuthorized ? "" : AuthorizedHint;
        dto["storedPath"] = FormatStoredPath(current.Id, relative);
    }

    private static string GetJsonStr(JsonElement el, string name)
        => el.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";

    private static string TrimDisplay(string display)
        => (display ?? "").Trim().TrimEnd('/');

    private static string LabelOf(string host)
    {
        string trimmed = TrimDisplay(host);
        int idx = trimmed.LastIndexOf('/');
        string last = idx >= 0 ? trimmed.Substring(idx + 1) : trimmed;
        return last.Length > 0 ? last : trimmed;
    }
}
