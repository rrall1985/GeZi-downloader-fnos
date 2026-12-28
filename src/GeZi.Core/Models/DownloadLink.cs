// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

namespace GeZi.Core.Models
{
    /// <summary>取直链接口返回的单条记录（drive 与分享下载共用）。</summary>
    public class DownloadLink
    {
        public string Fid { get; set; }
        public string DownloadUrl { get; set; }
        public string Name { get; set; }
        public long Size { get; set; }

        /// <summary>服务端返回的内容哈希；没有就为 null（完成时标记“未校验”）。</summary>
        public string Md5 { get; set; }
        public string Sha1 { get; set; }
        public string Sha256 { get; set; }

        /// <summary>
        /// 「为了取这条直链而转存到自己网盘」产生的文件（或临时目录）id。
        /// <para>
        /// 只有走「分享 → 转存 → 取链」这条路的网盘才会填（阿里、迅雷）。
        /// 夸克/UC 是免转存取链，这里恒为 null。
        /// </para>
        /// <para>
        /// 🚨 这个 id 的生命周期必须跟着**下载任务**走，不能取完链就删：
        /// 直链是 CDN 回源模式，源文件一删，正在下的分片全部回源失败 → 503 洪泛 + 速度崩。
        /// 清理由上层在任务进入终态（完成/失败/取消）时统一触发。
        /// </para>
        /// </summary>
        public string StoredId { get; set; }

        /// <summary>转存后**文件本身**的 id（换链复用副本时用；目录型副本可空，回落 StoredId）。</summary>
        public string StoredFileId { get; set; }

        /// <summary>
        /// 复用中转文件夹里已有副本时，该副本的 fid（上游 2026-12-20 转存去重）。
        /// 不登记清理（可能正被别的任务使用），只用于写回 SavedFid 供换链复用。
        /// </summary>
        public string ReusedStoredId { get; set; }

        /// <summary>
        /// 取链响应头下发的下载专用 Cookie（115 path 绑定 GuestCookie，
        /// 约 900 秒有效，CDN 只认这一条；其它网盘恒为 null）。
        /// 🚨 下载凭证：只进请求头，绝不进日志 / DTO / 落盘，
        /// 过期靠重新取链刷新。下载头注入时优先于账号 Cookie。
        /// </summary>
        public string GuestCookie { get; set; }

        /// <summary>
        /// 直链自带的并发上限（115 直链 URL 的 c 参数，0 = 不限）。
        /// 超过会 403「115 pmt 3-2」，建任务/续传的并发必须按此封顶。
        /// </summary>
        public int MaxConnections { get; set; }
    }
}
