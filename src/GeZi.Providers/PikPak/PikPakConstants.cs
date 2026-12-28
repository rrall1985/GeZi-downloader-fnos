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
using GeZi.Core.Api;

namespace GeZi.Providers.PikPak
{
    /// <summary>
    /// PikPak 端点与客户端身份（移植自上游 v2.5.0 <c>PikPakClient</c> 常量区）。
    /// <para>
    /// 两套客户端身份不可混用：账号密码登录走安卓客户端
    /// （<see cref="ClientId"/> + 设备指纹 + captcha_sign）；网页版
    /// （mypikpak.com）登录拿到的 refresh_token 属于网页
    /// <see cref="WebClientId"/>，用安卓 client_id 刷新必败
    /// （invalid_grant，上游 2026-12-26 实测）。网页令牌以
    /// <c>ppw:&lt;refresh_token&gt;|&lt;device_id&gt;|&lt;sub&gt;|&lt;captcha_token&gt;</c>
    /// 打包串保存，构造时由 <see cref="PikPakProtocol.UnpackCredential"/> 还原。
    /// </para>
    /// <para>
    /// ⚠️ 境外接口：api-drive / user.mypikpak.com 在国内直连通常不通，
    /// 必须经代理出口。fnOS 版不另开代理体系——客户端 handler 统一走
    /// <c>NetworkOptions.ApplyTo</c>（设置页显式代理 http/socks5/system），
    /// 下载直链走下载引擎同一代理代次。宿主接入时应在代理模式为 none
    /// 时给用户明确提示（文案见 <see cref="ProxyHint"/>），而不是让请求
    /// 静默超时。判断某 URL 是否 PikPak 域名用 <see cref="IsPikPakHost"/>，
    /// 供将来做「仅 PikPak 走代理」的分流规则。
    /// </para>
    /// </summary>
    public static class PikPakConstants
    {
        /// <summary>网盘业务 API（分享 / 文件 / 转存 / 容量）。</summary>
        public const string ApiBase = "https://api-drive.mypikpak.com";

        /// <summary>账号 API（登录 / 续期 / captcha 盾 / 用户信息）。</summary>
        public const string UserBase = "https://user.mypikpak.com";

        /// <summary>安卓客户端 client_id（账密登录与安卓令牌续期）。</summary>
        public const string ClientId = "YNxT9w7GMdWvEOKa";

        /// <summary>安卓客户端 client_secret（官方 App 内置的公开常量，非用户凭据）。</summary>
        public const string ClientSecret = "dbw2OtmVEeuUvIptb1Coyg";

        /// <summary>安卓客户端 UA。下载直链也用它（与上游 PanClientProfile 的 PikPak 档案一致）。</summary>
        public const string Ua = "ANDROID-com.pikcloud.pikpak/1.21.0";

        public const string ClientVersion = "1.21.0";
        public const string PackageName = "com.pikcloud.pikpak";

        /// <summary>网页版 client_id（ppw: 打包令牌续期专用，不带 client_secret）。</summary>
        public const string WebClientId = "YUMx5nI8ZU8Ap8pm";
        public const string WebVersion = "2.0.0";

        /// <summary>网页 captcha_sign 的固定时间戳（上游照抄网页端取值，不可改成当前时间）。</summary>
        public const string WebTimestamp = "1792067577543";
        public const string WebPackage = "mypikpak.com";
        public const string WebUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/127.0.0.0 Safari/537.36";
        public const string WebOrigin = "https://mypikpak.com";
        public const string WebReferer = "https://mypikpak.com/";

        /// <summary>分享链接的站点根（拼回分享 URL / 展示用）。</summary>
        public const string ShareBase = "https://mypikpak.com/s/";

        /// <summary>转存临时目录的父目录名（与上游一致：GeZi/t_xxxxxxxxxxxx）。</summary>
        public const string TempRootName = "GeZi";

        /// <summary>旧版临时目录前缀（清理遗留用，上游 PurgeLegacyTempFolders）。</summary>
        public const string LegacyTempPrefix = "GeZi临时转存_";

        /// <summary>代理未配置时给用户看的一句话（宿主在登录入口 / 解析失败时展示）。</summary>
        public const string ProxyHint =
            "PikPak 是境外服务，直连通常不通。请在「设置 → 代理」里配置可用的 "
            + "HTTP / SOCKS5 代理（或系统代理），并确认 mypikpak.com 走代理出口后重试。";

        /// <summary>能力声明（与上游 PanProviderRegistry 的 PikPak 条目一致）。</summary>
        public static PanCapabilities Capabilities()
        {
            return new PanCapabilities
            {
                // 分享没有免转存直链：必须 restore 到自己网盘的临时目录再取链。
                TransferFree = false,
                // 每个动作都要 shield/captcha 的 captcha_token，客户端自动申请；
                // 服务端要求人机验证（init 返回 url）时只能提示用户换网络/网页登录。
                NeedsCaptcha = true,
                // captcha_sign 签名（九轮 md5 + salt）。
                NeedsSignature = true,
                SupportsPasscode = true,
                SupportsSubFolder = true,
                RequiresLogin = true,
                Note = "账号密码登录（设备指纹 + captcha 签名），或粘贴 refresh_token；"
                     + "分享必须转存到自己的网盘再取链，下载结束后清理临时副本；"
                     + "境外接口需代理可达（设置页配置代理）。",
            };
        }

        /// <summary>
        /// 下载直链的请求头口径：只带安卓 UA。
        /// <para>
        /// 🚨 直链是预签名 CDN 地址，明确禁止带 Cookie / Authorization
        /// （把 Bearer 带上 CDN 既无必要也泄露凭据），也不带 Referer/Origin
        /// （安卓客户端身份没有网页来源）。与上游 PanClientProfile 的
        /// PikPak 档案（ForbiddenHeaders = Cookie/Authorization）一致；
        /// 宿主把 PanKind.PikPak 接进 PanClientProfile / DownloadManager
        /// 时照此抄，不要套夸克那套浏览器头。
        /// </para>
        /// </summary>
        public static Dictionary<string, string> DownloadHeaders()
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "User-Agent", Ua },
            };
        }

        /// <summary>
        /// 把下载头口径应用到目标字典：写入 UA，并剔除误传的
        /// Cookie / Authorization / Referer / Origin。
        /// </summary>
        public static void ApplyDownloadHeaders(IDictionary<string, string> target)
        {
            if (target == null)
                return;
            target["User-Agent"] = Ua;
            target.Remove("Cookie");
            target.Remove("Authorization");
            target.Remove("Referer");
            target.Remove("Origin");
        }

        /// <summary>是否为 PikPak 域名（代理分流判断；与上游 NetworkOptions.IsPikPakHost 一致）。</summary>
        public static bool IsPikPakHost(Uri uri)
        {
            if (uri == null)
                return false;
            string h = (uri.Host ?? "").ToLowerInvariant();
            return h == "mypikpak.com" || h.EndsWith(".mypikpak.com", StringComparison.Ordinal)
                || h == "pikpak.com" || h.EndsWith(".pikpak.com", StringComparison.Ordinal);
        }
    }
}
