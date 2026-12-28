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

using GeZi.Core.Api;

namespace GeZi.Providers.Pan115
{
    /// <summary>
    /// 115 网盘的端点与客户端档案（移植自上游 v2.5.0 Pan115Client 的常量区
    /// 与 PanClientProfile 的 Pan115 条目）。
    /// <para>
    /// 整合提示：协调者把 <c>PanKind.Pan115 = 5</c>（与上游一致，4 留给
    /// 移动云盘 C139）加进枚举后，PanClientProfile 应新增同值档案：
    /// ApiUserAgent=<see cref="WebUa"/>、DownloadUserAgent=<see cref="ClientUa"/>、
    /// Referer=<see cref="Referer"/>、Origin=<see cref="Origin"/>、
    /// ForbiddenHeaders 含 Cookie/Authorization（下载 Cookie 由
    /// <see cref="GeZi.Core.Models.DownloadLink.GuestCookie"/> 单独注入，见
    /// <see cref="Pan115Session.BuildDownloadHeaders"/>）。
    /// </para>
    /// </summary>
    public static class Pan115Constants
    {
        public const string DisplayName = "115网盘";

        /// <summary>网页 API（自有盘列目录 / 转存 / 删除 / 容量 / 用户信息）。</summary>
        public const string ApiBase = "https://webapi.115.com";

        /// <summary>分享快照接口基址（share/snap）。</summary>
        public const string ShareSnapBase = "https://115cdn.com/webapi";

        /// <summary>电脑端加密取链接口基址（app/share/downurl、app/chrome/downurl）。</summary>
        public const string ProApiBase = "https://proapi.115.com";

        /// <summary>分享页主机（分享接口 Referer 的来源）。</summary>
        public const string ShareHost = "https://115cdn.com";

        /// <summary>网页接口 UA。</summary>
        public const string WebUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/127.0.0.0 Safari/537.36";

        /// <summary>电脑端取链与直链下载 UA（115Browser；直链 CDN 按此校验）。</summary>
        public const string ClientUa = "Mozilla/5.0 115Browser/36.0.1";

        public const string Referer = "https://115.com/";
        public const string Origin = "https://115.com";

        /// <summary>凭证输入提示（Registry.CredentialHint 整合时直接引用）。</summary>
        public const string CredentialHint = "网页登录 Cookie（115.com，含 UID/CID/SEID）";

        /// <summary>
        /// 能力声明（与上游 Registry 的 Pan115 条目一致）。
        /// 客户端直接引用这里，整合前不依赖 Registry 的 switch；
        /// 协调者可让 <c>PanProviderRegistry.CapabilitiesOf(PanKind.Pan115)</c>
        /// 直接返回本方法结果，避免两处文案漂移。
        /// </summary>
        public static PanCapabilities Capabilities()
        {
            return new PanCapabilities
            {
                TransferFree = true,
                NeedsCaptcha = false,
                NeedsSignature = false,
                SupportsPasscode = true,
                SupportsSubFolder = true,
                RequiresLogin = true,
                Note = "网页 Cookie 登录（UID/CID/SEID）；分享默认先转存到临时文件夹再取链，"
                     + "容量不足时降级免转存直链（proapi app/share/downurl）；"
                     + "自有盘走电脑端加密 downurl。",
            };
        }
    }
}
