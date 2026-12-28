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

using System;
using System.Collections.Generic;

namespace GeZi.Providers.Tianyi
{
    /// <summary>
    /// 天翼云盘的端点与指纹（移植自上游 v2.5.0 <c>TianyiClient</c>，fnOS 版拆出常量）。
    /// <para>
    /// <b>通道：</b>主站 <c>cloud.189.cn/api/*.action</c> 网页接口，登录态是网页 Cookie
    /// （<c>COOKIE_LOGIN_USER</c> / <c>LOGIN_USER</c>）。上游首期就是 Cookie 导入登录，
    /// 没有扫码/短信纯协议实现；fnOS 版沿用「粘贴 Cookie 自动识别」路线
    /// （见 <see cref="TianyiLoginPaste"/>）。
    /// </para>
    /// <para>
    /// ⚠️ <b>登录 IP 绑定：</b><c>COOKIE_LOGIN_USER</c> 绑定登录时的出口 IP，
    /// API 请求出口不一致会返回 <c>check ip error</c>（上游 2026-12-26 实测）。
    /// 上游靠「登录窗口禁 IPv6 + API 强制 IPv4」对齐出口；fnOS 是服务端进程，
    /// 没有登录窗口，<see cref="TianyiClient"/> 在直连时强制 IPv4，
    /// 用户粘贴的 Cookie 需在与 fnOS 相同（或同 NAT 出口）的网络下取得。
    /// </para>
    /// </summary>
    public static class TianyiConstants
    {
        /// <summary>API 根地址（接口为 <c>{ApiBase}/{path}.action</c>）。</summary>
        public const string ApiBase = "https://cloud.189.cn/api";

        /// <summary>网页前端根地址（登录页、Referer）。</summary>
        public const string WebBase = "https://cloud.189.cn";

        public const string Referer = "https://cloud.189.cn/web/";
        public const string Origin = "https://cloud.189.cn";

        /// <summary>网页登录页（提示用户去这里登录后复制 Cookie）。</summary>
        public const string LoginUrl = "https://cloud.189.cn/web/";

        /// <summary>
        /// API 与下载共用的 UA（普通 Chrome 桌面版，与上游 v2.5.0 一致）。
        /// 协调者把天翼加进 <c>PanClientProfile</c> 时，Api/Download UA、
        /// Referer、Origin 应与这里逐字一致，ForbiddenHeaders 含 Cookie。
        /// </summary>
        public const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

        /// <summary>根目录 folderId。天翼根目录是 -11，不是 0（界面层传 "0" 时要映射）。</summary>
        public const string RootFolderId = "-11";

        /// <summary>主登录 Cookie 名（任一非空即视为有登录态）。</summary>
        public const string CookieLoginUser = "COOKIE_LOGIN_USER";
        public const string CookieLoginUserAlt = "LOGIN_USER";
        public const string CookieSessionId = "JSESSIONID";

        /// <summary>服务端会在响应 Set-Cookie 里轮换这三个 Cookie，必须合并回写（见 TianyiClient）。</summary>
        public static readonly string[] RotatingCookieNames =
        {
            CookieLoginUser, CookieLoginUserAlt, CookieSessionId,
        };

        /// <summary>单页条数（与上游一致，服务端接受 60）。</summary>
        public const int PageSize = 60;

        /// <summary>转存临时目录的父目录名（根目录下 <c>GeZi/t_&lt;随机&gt;</c>，与上游一致）。</summary>
        public const string TempRootFolderName = "GeZi";

        /// <summary>旧版临时转存目录名前缀（只清理本程序生成的旧命名，不碰用户目录）。</summary>
        public const string LegacyTempFolderPrefix = "GeZi临时转存_";

        /// <summary>
        /// 下载直链请求头：与 API 同一浏览器身份（UA/Referer/Origin），
        /// <b>绝不带 Cookie</b> —— 直链是签名 URL，把登录 Cookie 发给 CDN
        /// 既无必要也是凭据外泄。协调者接入 <c>PanClientProfile</c> 后，
        /// 下载层应改走档案的统一口径，这里保留为同值兜底与自测断言源。
        /// </summary>
        public static Dictionary<string, string> BuildDownloadHeaders()
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "User-Agent", UserAgent },
                { "Referer", Referer },
                { "Origin", Origin },
                { "Accept", "application/json, text/plain, */*" },
                { "Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8" },
                { "Cache-Control", "no-cache" },
                { "Pragma", "no-cache" },
                { "Sec-Fetch-Dest", "empty" },
                { "Sec-Fetch-Mode", "cors" },
                { "Sec-Fetch-Site", "same-site" },
            };
        }
    }
}
