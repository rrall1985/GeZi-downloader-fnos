// GeZi Web — 网关鉴权信任边界与 Unix socket 权限
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace GeZi.Web;

/// <summary>
/// 统一网关信任边界：
/// - 飞牛网关经 Unix socket 转发并注入 X-Trim-Userid（已校验 NAS 登录态）；
///   只有 Unix socket 连接才信任该头。
/// - standalone TCP 连接（容器 8080 / 独立端口）一律忽略 X-Trim-Userid，
///   设了 GEZI_WEB_PASSWORD 时必须 Basic 鉴权，未设时界面+日志明确警告。
/// 残余风险：同机其它进程/容器若能连上该 socket（设为 660 后限属主/属组），
/// 仍可冒充网关注入该头；socket 目录与权限是这条边界的全部防线，
/// 不要把 socket 目录共享给不可信容器。
/// </summary>
internal static class GatewayAuth
{
    /// <summary>Unix socket 连接的 LocalIpAddress 为 null；TCP 连接非 null。</summary>
    public static bool IsUnixSocketConnection(IPAddress localIpAddress)
        => localIpAddress == null;

    public static bool IsTrustedGatewayRequest(bool hasTrimUserIdHeader, IPAddress localIpAddress)
        => hasTrimUserIdHeader && IsUnixSocketConnection(localIpAddress);

    /// <summary>
    /// 解析 GEZI_GATEWAY_SOCKET_MODE（八进制字符串，默认 "666"）。
    /// 非法值回退 666 并返回 false 供调用方记日志。
    /// 默认 666：真机实测网关为 nginx www-data（gid 712）、socket 属主为
    /// 应用包用户且不同组，660 会使网关连不上（502）。已对齐属组
    /// （compose group_add 网关 gid + GEZI_GATEWAY_SOCKET_GID）时可设 660 收紧。
    /// </summary>
    public static bool TryParseSocketMode(string text, out UnixFileMode mode)
    {
        mode = UnixFileMode.UserRead | UnixFileMode.UserWrite
             | UnixFileMode.GroupRead | UnixFileMode.GroupWrite
             | UnixFileMode.OtherRead | UnixFileMode.OtherWrite; // 666
        if (string.IsNullOrWhiteSpace(text))
            return true;
        string s = text.Trim();
        if (s.Length < 3 || s.Length > 4)
            return false;
        int value = 0;
        foreach (char c in s)
        {
            if (c < '0' || c > '7') return false;
            value = value * 8 + (c - '0');
        }
        if (value > 0xFFF) return false;
        mode = (UnixFileMode)value;
        return true;
    }

    [DllImport("libc", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int chown(string pathname, int owner, int group);

    /// <summary>
    /// 可选：把 socket 属组改为网关进程组（GEZI_GATEWAY_SOCKET_GID），
    /// 使 660 下网关可连接。容器进程通常无权 chgrp 到非成员组，失败只记日志。
    /// </summary>
    public static bool TryChgrpSocket(string path, string gidText, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(gidText))
            return true;
        if (!int.TryParse(gidText.Trim(), out int gid) || gid < 0)
        {
            error = "GEZI_GATEWAY_SOCKET_GID 不是有效数字";
            return false;
        }
        try
        {
            if (chown(path, -1, gid) != 0)
            {
                error = "chgrp 失败 errno=" + Marshal.GetLastWin32Error();
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
