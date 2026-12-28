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
using GeZi.Core.Models;
using GeZi.Core.Support;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Xunlei;
using GeZi.Providers.C139;
using GeZi.Providers.Pan115;
using GeZi.Providers.Tianyi;
using GeZi.Providers.PikPak;

namespace GeZi.Providers
{
    /// <summary>创建一个网盘客户端的凭证集合。</summary>
    public sealed class PanCredential
    {
        /// <summary>
        /// 夸克 Cookie（<c>.quark.cn</c> 域）。
        /// <para>
        /// ⚠️ 与 <see cref="UcCookie"/> 是**两个不同的值**：夸克与 UC 的登录态
        /// 虽然都叫 <c>__puus</c>，但域不同、值也不同，混用会拿错账号。
        /// 早前这里只有一个 <c>Cookie</c> 字段，调用方得自己按网盘挑 —— 那是个隐患，
        /// 所以拆成两个显式字段，让类型系统帮忙挡住。
        /// </para>
        /// </summary>
        public string QuarkCookie { get; set; } = "";

        /// <summary>UC 网盘 Cookie（<c>.uc.cn</c> 域，含 <c>__puus</c>）。</summary>
        public string UcCookie { get; set; } = "";

        /// <summary>阿里云盘用 refresh_token。</summary>
        public string RefreshToken { get; set; } = "";

        /// <summary>
        /// 阿里云盘网页登录拿到的 access_token（与 <see cref="RefreshToken"/> 互斥）。
        /// <para>
        /// 🚨 这个字段必须传：新版阿里把 refresh_token 存在服务端 session，
        /// 网页登录只能拿到约 2 小时有效的 access_token。早前这里漏了它，
        /// 于是「网页登录成功后解析分享仍然失败」—— 客户端拿到空 refresh_token
        /// 就判自己没登录。
        /// </para>
        /// </summary>
        public string AccessToken { get; set; } = "";

        /// <summary>
        /// 阿里云盘的设备 ID（设备签名用）。与 <see cref="DevicePrivateKey"/> 成对。
        /// 取链/列目录都要签名，缺了会被拒。
        /// </summary>
        public string AliyunDeviceId { get; set; } = "";

        /// <summary>阿里云盘的设备私钥（64 hex secp256k1），与 <see cref="AliyunDeviceId"/> 成对。</summary>
        public string AliyunDevicePrivateKey { get; set; } = "";

        /// <summary>迅雷云盘用 pan_token（Authorization: Bearer）。</summary>
        public string PanToken { get; set; } = "";

        /// <summary>
        /// 迅雷账号登录（短信/密码）拿到的 refresh_token，可自动续期 pan_token。
        /// 与阿里 <see cref="RefreshToken"/> 是两套体系，必须分字段，混用会串号。
        /// 网页粘贴路线没有它（pan_token 约 2 小时过期且不可续）。
        /// </summary>
        public string XunleiRefreshToken { get; set; } = "";

        /// <summary>迅雷云盘的极验验证码 token（x-captcha-token）。</summary>
        public string CaptchaToken { get; set; } = "";

        /// <summary>
        /// 迅雷云盘的设备标识（<c>X-Device-Id</c>）。
        /// <para>
        /// 必须与**签发 token 的那台设备**一致：网页登录时它来自 Cookie 里的
        /// <c>deviceid=div101.&lt;32位&gt;</c>，账号登录时由 <c>devicesign</c> 推导。
        /// 留空会让客户端退回随机 GUID，服务端判"设备不匹配" → HTTP 400
        /// <c>captcha_required</c>（表现为"登录态无效"）。
        /// </para>
        /// </summary>
        public string DeviceId { get; set; } = "";

        /// <summary>
        /// 迅雷 App 体系（安卓协议）设备号（32 位 hex，上游 2026-12-27）。
        /// App 路线 captcha_sign 必须用它；用网页设备号 wdi10.… 算签名会 400 device not match。
        /// Web 宿主尚未单独持久化时可留空：客户端会从 32 位 hex 的 DeviceId 派生。
        /// </summary>
        public string XunleiAppDeviceId { get; set; } = "";

        /// <summary>移动云盘网页登录 Cookie（yun.139.com，含 authorization）。服务端 Set-Cookie 续期经快照回写。</summary>
        public string C139Cookie { get; set; } = "";

        /// <summary>115 网页登录 Cookie（115.com，含 UID/CID/SEID）。下载直链也要带（GuestCookie 优先）。</summary>
        public string Pan115Cookie { get; set; } = "";

        /// <summary>
        /// 天翼网页登录 Cookie（cloud.189.cn，含 COOKIE_LOGIN_USER，绑定登录 IP）。
        /// 服务端约 13 分钟轮换一次，轮换回写是登录态存活的关键。
        /// </summary>
        public string TianyiCookie { get; set; } = "";

        /// <summary>
        /// PikPak refresh_token 打包串（pprt: 安卓令牌 / ppw: 网页令牌）。
        /// 续期时服务端轮换，经 CredentialChanged 回写；与阿里/迅雷的
        /// refresh_token 是三套体系，必须分字段。
        /// </summary>
        public string PikPakRefreshToken { get; set; } = "";

        /// <summary>PikPak 设备指纹（32 hex）。登录时生成后永久复用，换设备易触发风控。</summary>
        public string PikPakDeviceId { get; set; } = "";

        public PanCredential Clone()
        {
            return new PanCredential
            {
                QuarkCookie = QuarkCookie ?? "",
                UcCookie = UcCookie ?? "",
                RefreshToken = RefreshToken ?? "",
                AccessToken = AccessToken ?? "",
                AliyunDeviceId = AliyunDeviceId ?? "",
                AliyunDevicePrivateKey = AliyunDevicePrivateKey ?? "",
                PanToken = PanToken ?? "",
                XunleiRefreshToken = XunleiRefreshToken ?? "",
                CaptchaToken = CaptchaToken ?? "",
                DeviceId = DeviceId ?? "",
                XunleiAppDeviceId = XunleiAppDeviceId ?? "",
                C139Cookie = C139Cookie ?? "",
                Pan115Cookie = Pan115Cookie ?? "",
                TianyiCookie = TianyiCookie ?? "",
                PikPakRefreshToken = PikPakRefreshToken ?? "",
                PikPakDeviceId = PikPakDeviceId ?? "",
            };
        }

        /// <summary>
        /// 把 provider 内部刷新后的凭据合并进来：只接受非空新值，
        /// 空值绝不覆盖已有凭据（鉴权失败时服务端常下发空 Cookie，
        /// 收下等于把用户登录态清空）。返回实际变化的字段名（不含值，
        /// 可安全打日志）。凭据续期回写的核心逻辑，纯函数可离线测。
        /// </summary>
        public List<string> MergeNonEmptyFrom(PanCredential other)
        {
            var changed = new List<string>();
            if (other == null)
                return changed;
            MergeField(changed, "QuarkCookie", other.QuarkCookie, v => QuarkCookie = v, () => QuarkCookie);
            MergeField(changed, "UcCookie", other.UcCookie, v => UcCookie = v, () => UcCookie);
            MergeField(changed, "RefreshToken", other.RefreshToken, v => RefreshToken = v, () => RefreshToken);
            MergeField(changed, "AccessToken", other.AccessToken, v => AccessToken = v, () => AccessToken);
            MergeField(changed, "AliyunDeviceId", other.AliyunDeviceId, v => AliyunDeviceId = v, () => AliyunDeviceId);
            MergeField(changed, "AliyunDevicePrivateKey", other.AliyunDevicePrivateKey, v => AliyunDevicePrivateKey = v, () => AliyunDevicePrivateKey);
            MergeField(changed, "PanToken", other.PanToken, v => PanToken = v, () => PanToken);
            MergeField(changed, "XunleiRefreshToken", other.XunleiRefreshToken, v => XunleiRefreshToken = v, () => XunleiRefreshToken);
            MergeField(changed, "CaptchaToken", other.CaptchaToken, v => CaptchaToken = v, () => CaptchaToken);
            MergeField(changed, "DeviceId", other.DeviceId, v => DeviceId = v, () => DeviceId);
            MergeField(changed, "XunleiAppDeviceId", other.XunleiAppDeviceId, v => XunleiAppDeviceId = v, () => XunleiAppDeviceId);
            MergeField(changed, "C139Cookie", other.C139Cookie, v => C139Cookie = v, () => C139Cookie);
            MergeField(changed, "Pan115Cookie", other.Pan115Cookie, v => Pan115Cookie = v, () => Pan115Cookie);
            MergeField(changed, "TianyiCookie", other.TianyiCookie, v => TianyiCookie = v, () => TianyiCookie);
            MergeField(changed, "PikPakRefreshToken", other.PikPakRefreshToken, v => PikPakRefreshToken = v, () => PikPakRefreshToken);
            MergeField(changed, "PikPakDeviceId", other.PikPakDeviceId, v => PikPakDeviceId = v, () => PikPakDeviceId);
            return changed;
        }

        private static void MergeField(List<string> changed, string name, string incoming,
            Action<string> set, Func<string> get)
        {
            if (string.IsNullOrEmpty(incoming))
                return;
            if (string.Equals(get() ?? "", incoming, StringComparison.Ordinal))
                return;
            set(incoming);
            changed.Add(name);
        }

        public bool HasAny
        {
            get
            {
                return !string.IsNullOrEmpty(QuarkCookie)
                    || !string.IsNullOrEmpty(UcCookie)
                    || !string.IsNullOrEmpty(RefreshToken)
                    || !string.IsNullOrEmpty(AccessToken)
                    || !string.IsNullOrEmpty(PanToken)
                    || !string.IsNullOrEmpty(XunleiRefreshToken)
                    || !string.IsNullOrEmpty(C139Cookie)
                    || !string.IsNullOrEmpty(Pan115Cookie)
                    || !string.IsNullOrEmpty(TianyiCookie)
                    || !string.IsNullOrEmpty(PikPakRefreshToken);
            }
        }
    }

    /// <summary>
    /// 网盘客户端注册表：把"网盘种类"映射到"具体实现"，并集中声明能力。
    /// <para>
    /// 上层（UI）只需要 <see cref="Create"/> 拿到 <see cref="IPanProvider"/>，
    /// 不需要知道背后是夸克、UC、阿里还是迅雷 —— 新增网盘时只改这一个文件。
    /// </para>
    /// </summary>
    public static class PanProviderRegistry
    {
        /// <summary>所有支持的网盘（顺序即 UI 展示顺序）。</summary>
        public static readonly PanKind[] All =
        {
            PanKind.Quark, PanKind.Uc, PanKind.Aliyun, PanKind.Xunlei,
            PanKind.C139, PanKind.Pan115, PanKind.Tianyi, PanKind.PikPak,
        };

        /// <summary>
        /// 创建指定网盘的客户端。凭证不足时不抛异常 —— 客户端自己会报告
        /// <see cref="IPanProvider.IsLoggedIn"/> 为 false，由 UI 引导登录。
        /// </summary>
        public static IPanProvider Create(PanKind kind, PanCredential cred)
        {
            if (cred == null)
                cred = new PanCredential();

            switch (kind)
            {
                case PanKind.Uc:
                    return new UcDriveClient(cred.UcCookie);

                case PanKind.Aliyun:
                    // 阿里有两条登录路线：refresh_token（可续期）与网页 access_token（约 2 小时）。
                    // 两者都要传进去，客户端自己按有没有 refresh_token 决定续期策略。
                    return new AliyunClient(cred.RefreshToken, null, null, cred.AccessToken,
                                            cred.AliyunDeviceId, cred.AliyunDevicePrivateKey);

                case PanKind.Xunlei:
                    return new XunleiClient(cred.PanToken, cred.CaptchaToken, null, cred.DeviceId, null,
                                       cred.XunleiRefreshToken, cred.XunleiAppDeviceId);

                case PanKind.C139:
                    return new C139Client(cred.C139Cookie);

                case PanKind.Pan115:
                    return new Pan115Client(cred.Pan115Cookie);

                case PanKind.Tianyi:
                    return new TianyiClient(cred.TianyiCookie);

                case PanKind.PikPak:
                    return new PikPakClient(cred.PikPakRefreshToken, cred.PikPakDeviceId);

                case PanKind.Quark:
                    // 夸克复用已验证的 QuarkClient，用适配器接入统一接口（不重写网络逻辑）。
                    // 注意用 QuarkCookie 而不是 UcCookie —— 两者是不同的登录态。
                    return new QuarkProviderAdapter(cred.QuarkCookie);

                default:
                    throw new ArgumentOutOfRangeException("kind");
            }
        }

        /// <summary>各网盘的能力声明（不需要创建客户端即可查询，UI 可用来预置界面）。</summary>
        public static PanCapabilities CapabilitiesOf(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "本项目的主力网盘，取链链路已长期验证。",
                    };
                case PanKind.Uc:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "与夸克同一套后端；支持 UC 浏览器扫码登录，免转存取链只需登录 Cookie（__puus）。",
                    };
                case PanKind.Aliyun:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = false,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "支持阿里云盘 App 扫码登录（refresh_token 可续期）；受账号等级与分享者设置限制。",
                    };
                case PanKind.Xunlei:
                    return new PanCapabilities
                    {
                        TransferFree = true,
                        NeedsCaptcha = true,
                        NeedsSignature = false,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "支持手机号短信 / 账号密码登录（refresh_token 自动续期）；"
                             + "取直链需要极验验证码 token，客户端会自动申请；"
                             + "分享文件需先转存到自己的网盘再取链，取完立即清理。",
                    };
                case PanKind.C139:
                    return C139Capabilities.Create();
                case PanKind.Pan115:
                    return Pan115Constants.Capabilities();
                case PanKind.Tianyi:
                    // 与 TianyiClient.Capabilities 同口径（能力声明在客户端，注册表照抄防漂移）。
                    return new PanCapabilities
                    {
                        TransferFree = false,
                        NeedsCaptcha = false,
                        NeedsSignature = true,
                        SupportsPasscode = true,
                        SupportsSubFolder = true,
                        RequiresLogin = true,
                        Note = "网页 Cookie 登录（cloud.189.cn，含 COOKIE_LOGIN_USER，绑定登录 IP）；"
                             + "分享必须先转存到临时目录再取链，下载结束后清理临时目录。",
                    };
                case PanKind.PikPak:
                    return PikPakConstants.Capabilities();
                default:
                    return new PanCapabilities();
            }
        }

        /// <summary>需要哪些凭证字段（UI 据此显示对应的输入框）。</summary>
        public static string CredentialHint(PanKind kind)
        {
            switch (kind)
            {
                case PanKind.Quark:
                case PanKind.Uc:
                    return "登录 Cookie（含 __puus）";
                case PanKind.Aliyun:
                    return "阿里云盘 App 扫码登录，或粘贴 refresh_token";
                case PanKind.Xunlei:
                    return "手机号短信 / 账号密码登录，或粘贴 pan_token（Cookie 串可自动识别）";
                case PanKind.C139:
                    return C139Capabilities.CredentialHint;
                case PanKind.Pan115:
                    return Pan115Constants.CredentialHint;
                case PanKind.Tianyi:
                    return "网页登录 Cookie（cloud.189.cn，含 COOKIE_LOGIN_USER）";
                case PanKind.PikPak:
                    return "账号密码登录，或粘贴 refresh_token（自动识别）";
                default:
                    return "";
            }
        }
    }
}