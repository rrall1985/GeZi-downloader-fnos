// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 移植自上游 GeZi-downloader v2.5.0 的 C139 Provider，适配 fnOS/.NET 10。

namespace GeZi.Providers.C139
{
    /// <summary>中国移动云盘（139/和彩云）的端点与渠道常量。</summary>
    public static class C139Constants
    {
        /// <summary>个人云 API 根（列目录/直链/任务/回收站）。</summary>
        public const string PersonalBase = "https://personal-kd-njs.yun.139.com/hcy";

        /// <summary>分享 API 根（AES 加密通道）。</summary>
        public const string ShareBase = "https://share-kd-njs.yun.139.com/yun-share/richlifeApp/devapp";

        /// <summary>容量等用户域 API 根。</summary>
        public const string UserBase = "https://user-njs.yun.139.com";

        /// <summary>嵌入式 WebView 登录页（手机 UA；PC SPA 在 WebView 会白屏）。</summary>
        public const string LoginUrl = "https://yun.139.com/m/#/login";

        /// <summary>桌面网页版（WebView2 完整环境可用）。</summary>
        public const string WebUrl = "https://yun.139.com/w/";

        public const string Origin = "https://yun.139.com";
        public const string Referer = "https://yun.139.com/";

        /// <summary>个人云 API 用 PC UA。</summary>
        public const string PcUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        /// <summary>分享接口必须浏览器 UA（okhttp 一类会被风控拒）。</summary>
        public const string MobileUserAgent =
            "Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/150.0.0.0 Mobile Safari/537.36";

        /// <summary>分享通道 AES-CBC 密钥（16 字节 ASCII，全账号共用）。</summary>
        public const string ShareAesKey = "PVGDwmcvfs1uV3d1";

        // ---- 个人云渠道头（缺渠道头会被网关判 04000005，不是登录失效） ----
        public const string ChannelSource = "10000034";
        public const string McloudVersion = "7.17.9";
        public const string McloudClient = "10701";
        public const string McloudChannel = "1000101";
        public const string McloudRoute = "001";
        public const string ModuleType = "100";
        public const string ApiVersion = "v1";
        public const string SvcType = "1";
        public const string M4cSrc = "10002";
        public const string M4cCaller = "PC";

        /// <summary>个人云 X-Deviceinfo（版本/浏览器指纹段与渠道头配套）。</summary>
        public const string DeviceInfo =
            "||9|7.17.9|chrome|116.0.0.0|2cdaf7ada9e353c70eba99092e177991||windows 10|zh-CN|||";

        /// <summary>x-yun-client-info 比 X-Deviceinfo 多一段固定尾巴。</summary>
        public const string ClientInfo = DeviceInfo + "dW5kZWZpbmVk||";

        // ---- 分享通道设备头（缺任一即 9530） ----
        public const string ShareDeviceInfo = "||3|12.27.0|||||chrome 150.0.0.0|360X444|zh-cn|||";
        public const string ShareChannelSrc = "10245500";
        public const string ShareMmSource = "0002";

        /// <summary>
        /// 下载请求头口径（与上游 PanClientProfile 的 C139 条目一致）：
        /// OBS 预签名直链只需 PC UA + Referer/Origin，**禁止**带 Cookie/Authorization
        /// （带了既无必要也把凭据送进 CDN 日志）。接入时把这组值写进
        /// GeZi.Core.Support.PanClientProfile，ForbiddenHeaders = { "Cookie", "Authorization" }。
        /// </summary>
        public const string DownloadUserAgent = PcUserAgent;
        public const string DownloadReferer = Referer;
        public const string DownloadOrigin = Origin;

        /// <summary>直链为 OBS 预签名，约 900 秒有效；403 即重取，不缓存直链。</summary>
        public const int LinkTtlSeconds = 900;

        /// <summary>异步任务轮询间隔与上限（与参考一致：800ms × 30）。</summary>
        public const int TaskPollMs = 800;
        public const int TaskPollMax = 30;
    }
}