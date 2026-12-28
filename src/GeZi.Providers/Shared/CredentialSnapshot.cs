// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using GeZi.Core.Api;
using GeZi.Providers.Aliyun;
using GeZi.Providers.Quark;
using GeZi.Providers.Uc;
using GeZi.Providers.Xunlei;
using GeZi.Providers.C139;
using GeZi.Providers.Pan115;
using GeZi.Providers.Tianyi;
using GeZi.Providers.PikPak;

namespace GeZi.Providers.Shared
{
    /// <summary>
    /// 从 provider 实例提取「当前凭据快照」，供上层（Web 版 GeZiState）
    /// 把内部刷新后的登录态回写持久化。各家的刷新点：
    /// 夸克 __puus 续期（CookieChanged 事件 + CookieStr）、UC Set-Cookie
    /// 合并进会话（CookieStr）、阿里 refresh_token 单次轮换与设备生成
    /// （RefreshToken/AccessToken/DeviceId/DevicePrivateKey）、迅雷
    /// captcha 自动申请与 device_id 更新（CaptchaToken/DeviceId）。
    /// 迅雷账号登录的 refresh_token 可自动续期 pan_token（轮换后经
    /// CredentialChanged 回写）；网页粘贴路线没有 refresh_token，
    /// 快照只带回原值，合并时不会产生变化。
    /// 新四家：移动云盘/115/天翼都是 Cookie 轮换合并（天翼约 13 分钟
    /// 一轮，不回写登录态很快失效）；PikPak 是 refresh_token 打包串
    /// 轮换 + 设备指纹。
    /// </summary>
    public static class CredentialSnapshot
    {
        public static PanCredential FromProvider(IPanProvider provider)
        {
            if (provider == null)
                return null;
            switch (provider)
            {
                case QuarkProviderAdapter quark:
                    return new PanCredential { QuarkCookie = quark.Inner.CookieStr ?? "" };
                case UcDriveClient uc:
                    return new PanCredential { UcCookie = uc.CookieStr ?? "" };
                case AliyunClient aliyun:
                    return new PanCredential
                    {
                        RefreshToken = aliyun.RefreshToken,
                        AccessToken = aliyun.AccessToken,
                        AliyunDeviceId = aliyun.DeviceId,
                        AliyunDevicePrivateKey = aliyun.DevicePrivateKey,
                    };
                case XunleiClient xunlei:
                    return new PanCredential
                    {
                        PanToken = xunlei.PanToken,
                        XunleiRefreshToken = xunlei.RefreshToken,
                        CaptchaToken = xunlei.CaptchaToken,
                        DeviceId = xunlei.DeviceId,
                    };
                case C139Client c139:
                    return new PanCredential { C139Cookie = c139.CookieStr ?? "" };
                case Pan115Client pan115:
                    return new PanCredential { Pan115Cookie = pan115.CookieStr ?? "" };
                case TianyiClient tianyi:
                    return new PanCredential { TianyiCookie = tianyi.CookieStr ?? "" };
                case PikPakClient pikpak:
                    return new PanCredential
                    {
                        PikPakRefreshToken = pikpak.CurrentRefreshToken ?? "",
                        PikPakDeviceId = pikpak.DeviceId ?? "",
                    };
                default:
                    return null;
            }
        }

        /// <summary>
        /// 订阅 provider 的凭据变化事件（有则订）。返回退订动作。
        /// handler 只应做「取快照并回写」，不要抛异常。
        /// </summary>
        public static Action SubscribeChanged(IPanProvider provider, Action onChanged)
        {
            if (provider == null || onChanged == null)
                return () => { };
            switch (provider)
            {
                case QuarkProviderAdapter quark:
                    quark.Inner.CookieChanged += onChanged;
                    return () => quark.Inner.CookieChanged -= onChanged;
                case UcDriveClient uc:
                    uc.CredentialChanged += onChanged;
                    return () => uc.CredentialChanged -= onChanged;
                case AliyunClient aliyun:
                    aliyun.CredentialChanged += onChanged;
                    return () => aliyun.CredentialChanged -= onChanged;
                case XunleiClient xunlei:
                    xunlei.CredentialChanged += onChanged;
                    return () => xunlei.CredentialChanged -= onChanged;
                case C139Client c139:
                    c139.CredentialChanged += onChanged;
                    return () => c139.CredentialChanged -= onChanged;
                case Pan115Client pan115:
                    pan115.CredentialChanged += onChanged;
                    return () => pan115.CredentialChanged -= onChanged;
                case TianyiClient tianyi:
                    tianyi.CredentialChanged += onChanged;
                    return () => tianyi.CredentialChanged -= onChanged;
                case PikPakClient pikpak:
                    pikpak.CredentialChanged += onChanged;
                    return () => pikpak.CredentialChanged -= onChanged;
                default:
                    return () => { };
            }
        }
    }
}
