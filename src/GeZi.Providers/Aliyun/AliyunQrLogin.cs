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
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Support;

namespace GeZi.Providers.Aliyun
{
    /// <summary>阿里 passport 扫码轮询阶段（与夸克/UC 的 QrLoginStage 对齐命名）。</summary>
    public enum AliyunQrStage
    {
        WaitingScan,        // NEW
        ScannedWaitConfirm, // SCANED
        Expired,            // EXPIRED / CANCELED
        Confirmed,          // CONFIRMED 且已解析出 token
    }

    public sealed class AliyunQrCode
    {
        public bool Ok;
        public string T = "";
        public string Ck = "";
        /// <summary>二维码内容（codeContent），前端直接渲染成二维码。</summary>
        public string CodeContent = "";
        public string Error = "";
    }

    public sealed class AliyunQrPollResult
    {
        public AliyunQrStage Stage = AliyunQrStage.WaitingScan;
        /// <summary>服务端原始 qrCodeStatus（NEW/SCANED/CONFIRMED/EXPIRED…），未识别时原样带回。</summary>
        public string RawStatus = "";
        public string Message = "";
        public string AccessToken = "";
        public string RefreshToken = "";
    }

    /// <summary>
    /// 阿里云盘 passport 扫码登录（官方网页版同款）：
    /// generate.do 取 {t, ck, codeContent} → 手机 App 扫码确认 →
    /// query.do 轮询，CONFIRMED 时 bizExt（base64 JSON）里的
    /// pds_login_result 带 accessToken/refreshToken。
    /// 这是超越「网页粘贴 access_token」的关键：refresh_token 可长期续期。
    /// 解析逻辑全部做成纯函数（ParseGenerate/ParsePoll/ParseBizExt），可离线测；
    /// 本类不记录任何 token 到日志。
    /// </summary>
    public sealed class AliyunQrLoginService : IDisposable
    {
        public const string DefaultPassportBase = "https://passport.aliyundrive.com";

        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;
        private readonly string _base;

        /// <param name="passportBase">passport 根地址（测试时可指向本地 mock）。</param>
        public AliyunQrLoginService(string passportBase = null)
        {
            _base = string.IsNullOrEmpty(passportBase)
                ? DefaultPassportBase : passportBase.TrimEnd('/');
            _handler = new HttpClientHandler
            {
                UseCookies = false,
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            };
            NetworkOptions.ApplyTo(_handler);
            _http = new HttpClient(_handler) { Timeout = TimeSpan.FromSeconds(20) };
        }

        public async Task<AliyunQrCode> GenerateAsync(CancellationToken cancel = default)
        {
            try
            {
                string url = _base + "/newlogin/qrcode/generate.do"
                    + "?appName=aliyun_drive&fromSite=52&appEntrance=web&isMobile=false"
                    + "&lang=zh_CN&returnUrl=&bizParams=&_bx-v=2.2.3";
                string raw = await SendRawAsync(HttpMethod.Get, url, null, cancel)
                    .ConfigureAwait(false);
                return ParseGenerate(raw);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new AliyunQrCode
                {
                    Ok = false,
                    Error = "获取阿里云盘扫码二维码失败：" + RootMessage(ex),
                };
            }
        }

        /// <summary>单次轮询。网络异常不抛，返回 WaitingScan + 原因，会话保留。</summary>
        public async Task<AliyunQrPollResult> PollOnceAsync(string t, string ck,
            CancellationToken cancel = default)
        {
            try
            {
                string url = _base + "/newlogin/qrcode/query.do"
                    + "?appName=aliyun_drive&fromSite=52&_bx-v=2.2.3";
                var form = new Dictionary<string, string>
                {
                    { "t", t ?? "" },
                    { "ck", ck ?? "" },
                };
                string raw = await SendRawAsync(HttpMethod.Post, url, form, cancel)
                    .ConfigureAwait(false);
                return ParsePoll(raw);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return new AliyunQrPollResult
                {
                    Stage = AliyunQrStage.WaitingScan,
                    Message = "轮询暂时失败，继续等待：" + RootMessage(ex),
                };
            }
        }

        // ---------------- 纯函数解析（离线可测） ----------------

        /// <summary>qrCodeStatus → 阶段映射。未知状态按「已扫码待确认」处理并原样带回，不吞信息。</summary>
        public static AliyunQrStage MapStatus(string qrCodeStatus)
        {
            switch ((qrCodeStatus ?? "").Trim().ToUpperInvariant())
            {
                case "NEW":
                case "":
                    return AliyunQrStage.WaitingScan;
                case "SCANED":
                case "SCANNED":
                    return AliyunQrStage.ScannedWaitConfirm;
                case "EXPIRED":
                case "CANCELED":
                case "CANCELLED":
                case "TIMEOUT":
                    return AliyunQrStage.Expired;
                case "CONFIRMED":
                    return AliyunQrStage.Confirmed;
                default:
                    return AliyunQrStage.ScannedWaitConfirm;
            }
        }

        public static AliyunQrCode ParseGenerate(string json)
        {
            var data = ContentData(json);
            string t = FirstString(data, "t");
            string ck = FirstString(data, "ck");
            string code = FirstString(data, "codeContent", "code_content", "qrCodeUrl", "url");
            if (string.IsNullOrEmpty(t) || string.IsNullOrEmpty(ck)
                || string.IsNullOrEmpty(code))
            {
                return new AliyunQrCode
                {
                    Ok = false,
                    Error = "获取阿里云盘扫码二维码失败："
                        + (ExtractMessage(json) ?? "服务端未返回二维码参数"),
                };
            }
            return new AliyunQrCode { Ok = true, T = t, Ck = ck, CodeContent = code };
        }

        public static AliyunQrPollResult ParsePoll(string json)
        {
            var data = ContentData(json);
            string status = FirstString(data, "qrCodeStatus", "qr_code_status", "status") ?? "";
            var result = new AliyunQrPollResult
            {
                RawStatus = status,
                Stage = MapStatus(status),
                Message = ExtractMessage(json) ?? "",
            };
            if (result.Stage == AliyunQrStage.Confirmed)
            {
                string bizExt = FirstString(data, "bizExt", "biz_ext");
                var (access, refresh) = ParseBizExt(bizExt);
                // 少数版本把 token 直接放在 data 上，兜底取一遍
                if (string.IsNullOrEmpty(access))
                    access = FirstString(data, "accessToken", "access_token") ?? "";
                if (string.IsNullOrEmpty(refresh))
                    refresh = FirstString(data, "refreshToken", "refresh_token") ?? "";
                result.AccessToken = access ?? "";
                result.RefreshToken = refresh ?? "";
                if (string.IsNullOrEmpty(result.AccessToken)
                    && string.IsNullOrEmpty(result.RefreshToken))
                {
                    // 已确认却没解析出 token：如实报错并按过期处理让用户刷新，
                    // 绝不把「确认了」伪装成「登录成功」。
                    result.Stage = AliyunQrStage.Expired;
                    result.Message = "已确认扫码，但未能解析登录令牌，请刷新二维码重试。";
                }
            }
            return result;
        }

        /// <summary>
        /// 解析 bizExt：base64(JSON)，内含 pds_login_result（对象或 JSON 字符串），
        /// 字段兼容 accessToken/access_token、refreshToken/refresh_token。
        /// 解析失败返回空串对，不抛异常、不回吐原文（里面有 token）。
        /// </summary>
        public static (string accessToken, string refreshToken) ParseBizExt(string bizExt)
        {
            if (string.IsNullOrWhiteSpace(bizExt))
                return ("", "");
            try
            {
                string json = DecodeBase64Loose(bizExt.Trim());
                if (json == null)
                    return ("", "");
                object root = PanJson.Deserialize(json);
                object login = PanJson.Get(root, "pds_login_result")
                               ?? PanJson.Get(root, "pdsLoginResult")
                               ?? root;
                if (login is string loginJson)
                    login = PanJson.Deserialize(loginJson);
                string access = FirstString(login, "accessToken", "access_token");
                string refresh = FirstString(login, "refreshToken", "refresh_token");
                return (access ?? "", refresh ?? "");
            }
            catch
            {
                return ("", "");
            }
        }

        /// <summary>宽松 base64：兼容 URL-safe 字母表与缺失填充；不是 base64 返回 null。</summary>
        public static string DecodeBase64Loose(string value)
        {
            if (string.IsNullOrEmpty(value))
                return null;
            string s = value.Replace('-', '+').Replace('_', '/');
            int pad = s.Length % 4;
            if (pad == 2) s += "==";
            else if (pad == 3) s += "=";
            else if (pad == 1) return null;
            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(s));
            }
            catch
            {
                return null;
            }
        }

        private static object ContentData(string json)
        {
            object root = PanJson.Deserialize(json ?? "");
            object content = PanJson.Get(root, "content");
            object data = PanJson.Get(content, "data") ?? PanJson.Get(root, "data");
            return data ?? content ?? root;
        }

        private static string ExtractMessage(string json)
        {
            object root = PanJson.Deserialize(json ?? "");
            string msg = FirstString(root, "message", "msg", "errorMessage");
            if (!string.IsNullOrEmpty(msg))
                return msg;
            object content = PanJson.Get(root, "content");
            return FirstString(content, "message", "msg");
        }

        private static string FirstString(object obj, params string[] keys)
        {
            if (obj == null)
                return null;
            foreach (var k in keys)
            {
                string v = PanJson.AsString(PanJson.Get(obj, k));
                if (!string.IsNullOrEmpty(v))
                    return v;
                // t/ck 偶尔是数字型，AsString 取不到时用 AsLong 兜底
                long n = PanJson.AsLong(PanJson.Get(obj, k));
                if (n != 0)
                    return n.ToString();
            }
            return null;
        }

        // ---------------- HTTP ----------------

        private async Task<string> SendRawAsync(HttpMethod method, string url,
            Dictionary<string, string> form, CancellationToken cancel)
        {
            using (var req = new HttpRequestMessage(method, url))
            {
                req.Headers.TryAddWithoutValidation("User-Agent", AliyunConstants.ApiUa);
                req.Headers.TryAddWithoutValidation("Referer", AliyunConstants.Referer);
                req.Headers.TryAddWithoutValidation("Origin", AliyunConstants.Origin);
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
                if (form != null)
                    req.Content = new FormUrlEncodedContent(form);
                using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                    return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        private static string RootMessage(Exception ex)
        {
            var e = ex;
            int guard = 0;
            while (e.InnerException != null && guard++ < 8)
                e = e.InnerException;
            return e.GetType().Name + ": " + e.Message;
        }

        public void Dispose()
        {
            try { _http.Dispose(); } catch { /* Dispose 不应抛 */ }
            try { _handler.Dispose(); } catch { /* 同上 */ }
        }
    }
}
