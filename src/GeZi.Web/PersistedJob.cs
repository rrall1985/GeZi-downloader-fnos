// GeZi Web — 下载任务持久化记录
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using GeZi.Core.Support;

namespace GeZi.Web;

/// <summary>
/// 任务持久化记录，存 gezi.state.json 的 Jobs 节点（JSON，与账号同文件复用
/// 原子写；量级为百条级，SQLite 无必要）。不含账号凭据明文：只存账号 id，
/// 分享提取码与文件 token 经 SecretProtector 加密。直链不落盘（会过期，
/// 续传时凭分享引用重新取链），断点进度靠目标文件旁的 .geziresume。
/// </summary>
public sealed class PersistedJob
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string PanKind { get; set; } = "";
    public string AccountId { get; set; } = "";

    /// <summary>相对下载根目录的保存目录（展示与恢复都用它，禁止绝对路径）。</summary>
    public string DestDir { get; set; } = "";

    /// <summary>分享内相对路径（递归解析），恢复时保持目录结构。</summary>
    public string RelativePath { get; set; } = "";

    public long Size { get; set; }
    public long Downloaded { get; set; }
    public double Percent { get; set; }

    /// <summary>queued/downloading/paused/pending/completed/error/cancelled。</summary>
    public string Status { get; set; } = "queued";
    public string Phase { get; set; } = "";
    public string Error { get; set; } = "";
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
    public long FinishedAt { get; set; }

    /// <summary>
    /// 任务来源："share"（分享下载，默认）/ "own"（我的网盘）。
    /// 旧 JSON 无此字段时反序列化为默认值 "share"，向后兼容；
    /// own 任务续传走 GetOwnDownloadLinksAsync，不要求 ShareId。
    /// </summary>
    public string SourceKind { get; set; } = "share";

    // 分享引用（续传重新取链用）；提取码加密
    public string ShareId { get; set; } = "";
    public string SharePasscode { get; set; } = "";
    public string ShareStartFid { get; set; } = "0";

    // 源文件条目（重新取链用）；token 加密
    public string FileFid { get; set; } = "";
    public string FileToken { get; set; } = "";
    public string FileMd5 { get; set; } = "";

    /// <summary>源文件 SHA256（接口给出时；完成哈希校验用）。旧 JSON 无此字段为空串。</summary>
    public string FileSha256 { get; set; } = "";

    /// <summary>转存临时文件 id（下载完成后清理；中断恢复后仍要清）。</summary>
    public List<string> StoredIds { get; set; } = new();

    /// <summary>建任务时的连接数覆盖（0 = 自动/跟随设置）。</summary>
    public int ChunkCount { get; set; }

    public bool IsFinished => Status is "completed" or "error" or "cancelled";

    /// <summary>
    /// 重启恢复状态机：下载中/排队被中断 → pending（待续传）；
    /// 已暂停保持 paused（同样可一键继续）；终态原样作为历史。
    /// </summary>
    public static string StatusAfterRestart(string status) => status switch
    {
        "downloading" or "queued" => "pending",
        "paused" => "paused",
        "pending" => "pending",
        "completed" => "completed",
        "error" => "error",
        "cancelled" => "cancelled",
        _ => "pending",
    };

    public string PlainPasscode() => SecretProtector.UnprotectField(SharePasscode ?? "");
    public string PlainFileToken() => SecretProtector.UnprotectField(FileToken ?? "");

    public void SetPasscode(string plain)
        => SharePasscode = SecretProtector.ProtectField(plain ?? "");
    public void SetFileToken(string plain)
        => FileToken = SecretProtector.ProtectField(plain ?? "");

    public PersistedJob Clone()
    {
        var c = (PersistedJob)MemberwiseClone();
        c.StoredIds = new List<string>(StoredIds ?? new List<string>());
        return c;
    }
}
