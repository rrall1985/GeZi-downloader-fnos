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
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Providers.Shared;

namespace GeZi.Providers.PikPak
{
    /// <summary>
    /// PikPak 纯协议层（无网络，可离线自测）：captcha_sign 签名、凭据打包串、
    /// 响应条目映射、错误中文化、登录态分类。
    /// 移植自上游 v2.5.0 <c>PikPakClient</c> 的静态部分与
    /// <c>PanLoginState</c> 的 PikPak 分类（fnOS 共享分类器尚无 PikPak 条目，
    /// 先在本目录内实现，宿主接入时可上移到 Shared）。
    /// </summary>
    public static class PikPakProtocol
    {
        // captcha_sign 的 9 轮 salt（索引 0 为空串），顺序不可改（上游照抄官方安卓端）。
        private static readonly string[] SignSalts =
        {
            "",
            "E32cSkYXC2bciKJGxRsE8ZgwmH/YwkvpD6/O9guSOa2irCwciH4xPHaH",
            "QtqgfMgHP2TFl",
            "zOKgHT56L7nIzFzDpUGhpWFrgP53m3G6ML",
            "S",
            "THxpsktzfFXizUv7DK1y/N7NZ1WhayViluBEvAJJ8bA1Wr6",
            "y9PXH3xGUhG/zQI8CaapRw2LhldCaFM9CRlKpZXJvj+pifu",
            "+RaaG7T8FRTI4cP019N5y9ofLyHE9ySFUr",
            "6Pf1l8UTeuzYldGtb/d",
        };

        // 网页版 captcha_sign 的盐（上游照抄网页端）。
        private static readonly string[] WebSalts =
        {
            "C9qPpZLN8ucRTaTiUMWYS9cQvWOE",
            "+r6CQVxjzJV6LCV",
            "F",
            "pFJRC",
            "9WXYIDGrwTCz2OiVlgZa90qpECPD6olt",
            "/750aCr4lm/Sly/c",
            "RB+DT/gZCrbV",
            "",
            "CyLsf7hdkIRxRm215hl",
            "7xHvLi2tOYP0Y92b",
            "ZGTXXxu8E/MIWaEDB+Sm/",
            "1UI3",
            "E7fP5Pfijd+7K+t6Tg/NhuLq0eEUVChpJSkrKxpO",
            "ihtqpG6FMt65+Xk+tWUH2",
            "NhXXU9rg4XXdzo7u5o",
        };

        /// <summary>captcha_sign = "1." + 九轮 md5(client_id+version+package+device+ts + salt[i])。</summary>
        public static string CaptchaSign(string deviceId, string timestampMs)
        {
            string s = PikPakConstants.ClientId + PikPakConstants.ClientVersion
                + PikPakConstants.PackageName + (deviceId ?? "") + (timestampMs ?? "");
            foreach (string salt in SignSalts)
                s = Md5Hex(s + salt);
            return "1." + s;
        }

        /// <summary>网页版 captcha_sign（网页 client_id + 网页盐 + 固定时间戳）。</summary>
        public static string WebCaptchaSign(string deviceId)
        {
            string s = PikPakConstants.WebClientId + PikPakConstants.WebVersion
                + PikPakConstants.WebPackage + (deviceId ?? "") + PikPakConstants.WebTimestamp;
            foreach (string salt in WebSalts)
                s = Md5Hex(s + salt);
            return "1." + s;
        }

        internal static string Md5Hex(string s)
        {
            using (var md5 = MD5.Create())
            {
                byte[] h = md5.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
                var sb = new StringBuilder(h.Length * 2);
                foreach (byte b in h)
                    sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>
        /// 令牌指纹：SHA256 前 6 字节 hex + 长度。诊断日志只许打这个，
        /// 绝不打令牌原文（凭据不进日志）。
        /// </summary>
        public static string Fingerprint(string token)
        {
            if (string.IsNullOrEmpty(token))
                return "<空>";
            using (var sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(token));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 6; i++)
                    sb.Append(h[i].ToString("x2"));
                return sb.ToString() + "(" + token.Length + ")";
            }
        }

        internal static string ShortId(string id)
        {
            if (string.IsNullOrEmpty(id))
                return "<空>";
            return id.Substring(0, Math.Min(8, id.Length)) + "…(" + id.Length + ")";
        }

        // ---------------- 凭据打包串 ----------------

        /// <summary>还原后的 PikPak 凭据（refresh_token + 设备指纹 + 网页身份标记）。</summary>
        public sealed class Credential
        {
            public string RefreshToken = "";
            public string DeviceId = "";
            public string Sub = "";
            public string CaptchaToken = "";
            /// <summary>true = 网页版令牌（ppw:），续期须用网页 client_id。</summary>
            public bool WebClient;
        }

        /// <summary>
        /// 解析落盘凭据串。三种形态（上游口径）：
        /// <list type="bullet">
        /// <item><c>ppw:&lt;refresh_token&gt;|&lt;device_id&gt;|&lt;sub&gt;|&lt;captcha_token&gt;</c>
        /// 网页令牌打包串（兼容旧 3 段：第 3 段以 ck0. 开头当 captcha_token，否则当 sub）；</item>
        /// <item><c>pprt:&lt;refresh_token&gt;</c> 安卓令牌（设备指纹另存字段）；</item>
        /// <item>裸 refresh_token。</item>
        /// </list>
        /// <paramref name="savedDeviceId"/> 为配置里单独保存的设备指纹（安卓路线）；
        /// 打包串自带设备时以打包串为准。两者都空时生成新指纹——调用方须把
        /// <see cref="Credential.DeviceId"/> 落盘复用，否则每次都是新设备、易触发风控。
        /// </summary>
        public static Credential UnpackCredential(string packed, string savedDeviceId)
        {
            var cred = new Credential();
            string raw = (packed ?? "").Trim();
            if (raw.StartsWith("ppw:", StringComparison.Ordinal))
            {
                cred.WebClient = true;
                string[] parts = raw.Substring(4).Split('|');
                cred.RefreshToken = parts.Length > 0 ? parts[0].Trim() : "";
                string webDev = parts.Length > 1 ? parts[1].Trim() : "";
                string p2 = parts.Length > 2 ? parts[2].Trim() : "";
                string p3 = parts.Length > 3 ? parts[3].Trim() : "";
                cred.DeviceId = !string.IsNullOrEmpty(webDev) ? webDev
                    : (!string.IsNullOrEmpty(savedDeviceId) ? savedDeviceId.Trim() : NewDeviceId());
                if (!string.IsNullOrEmpty(p3))
                {
                    cred.Sub = p2;
                    cred.CaptchaToken = p3;
                }
                else if (p2.StartsWith("ck0.", StringComparison.Ordinal))
                {
                    cred.CaptchaToken = p2;
                }
                else
                {
                    cred.Sub = p2;
                }
            }
            else
            {
                cred.RefreshToken = raw.StartsWith("pprt:", StringComparison.Ordinal)
                    ? raw.Substring(5).Trim()
                    : raw;
                cred.DeviceId = !string.IsNullOrEmpty(savedDeviceId)
                    ? savedDeviceId.Trim() : NewDeviceId();
            }
            return cred;
        }

        /// <summary>
        /// 打包回落盘串。网页令牌保留 ppw: 四段（丢了 client 身份/设备就续不了期）；
        /// 安卓令牌统一加 pprt: 前缀，与其它网盘的 refresh_token 区分、防串号。
        /// </summary>
        public static string PackCredential(Credential cred)
        {
            if (cred == null || string.IsNullOrEmpty(cred.RefreshToken))
                return "";
            if (cred.WebClient)
                return "ppw:" + cred.RefreshToken + "|" + (cred.DeviceId ?? "")
                    + "|" + (cred.Sub ?? "") + "|" + (cred.CaptchaToken ?? "");
            return "pprt:" + cred.RefreshToken;
        }

        /// <summary>新设备指纹（32 hex，与上游一致）。生成后必须落盘永久复用。</summary>
        public static string NewDeviceId()
        {
            return Guid.NewGuid().ToString("N");
        }

        // ---------------- 条目映射 ----------------

        /// <summary>
        /// 分享列表条目映射。嵌套目录的 Fid 存为「祖先/…/自身」路径串：
        /// restore 时要拆出 file_ids（末段）与 ancestor_ids（其余每段），
        /// 只存自身 id 会丢祖先链、转存嵌套文件失败（上游口径）。
        /// </summary>
        public static List<PanFileEntry> MapShareFiles(object files, string parentPath)
        {
            var list = new List<PanFileEntry>();
            foreach (object o in PanJson.AsArray(files) ?? new object[0])
            {
                string id = PanJson.AsString(PanJson.Get(o, "id")) ?? "";
                if (id.Length == 0)
                    continue;
                bool dir = PanJson.AsString(PanJson.Get(o, "kind")) == "drive#folder";
                string full = string.IsNullOrEmpty(parentPath) ? id : parentPath + "/" + id;
                var entry = new PanFileEntry
                {
                    Fid = full,
                    Name = PanJson.AsString(PanJson.Get(o, "name")) ?? "",
                    Size = PanJson.AsLong(PanJson.Get(o, "size")),
                    IsDir = dir,
                    Token = full,
                };
                ApplyHashes(entry, o);
                list.Add(entry);
            }
            return list;
        }

        /// <summary>自有网盘条目映射（统一 QuarkFileEntry 模型）。</summary>
        public static QuarkFileEntry MapOwnEntry(object o)
        {
            string id = PanJson.AsString(PanJson.Get(o, "id")) ?? "";
            if (id.Length == 0)
                return null;
            return new QuarkFileEntry
            {
                Fid = id,
                Name = PanJson.AsString(PanJson.Get(o, "name")) ?? "",
                Size = PanJson.AsLong(PanJson.Get(o, "size")),
                IsDir = PanJson.AsString(PanJson.Get(o, "kind")) == "drive#folder",
                Token = id,
            };
        }

        /// <summary>
        /// 服务端哈希（有就带上供下载完成校验）。只认明确命名的
        /// md5/sha1/sha256 字段；PikPak 的裸 <c>hash</c> 字段算法不明，
        /// 不猜、不填，免得校验必然对不上反而误报文件损坏。
        /// </summary>
        internal static void ApplyHashes(PanFileEntry entry, object o)
        {
            entry.Md5 = NullIfEmpty(PanJson.AsString(PanJson.Get(o, "md5")));
            entry.Sha1 = NullIfEmpty(PanJson.AsString(PanJson.Get(o, "sha1")));
            entry.Sha256 = NullIfEmpty(PanJson.AsString(PanJson.Get(o, "sha256")));
        }

        internal static string NullIfEmpty(string s)
        {
            return string.IsNullOrEmpty(s) ? null : s;
        }

        /// <summary>路径串末段（分享子目录的真实 parent_id）。</summary>
        public static string LastSegment(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "";
            int i = path.LastIndexOf('/');
            return i >= 0 ? path.Substring(i + 1) : path;
        }

        /// <summary>
        /// 把选中条目的路径串拆成 restore 需要的 file_ids + ancestor_ids。
        /// ancestor_ids 要的是每一级祖先 id（去重保序），不是拼起来的整条路径。
        /// </summary>
        public static void SplitRestoreIds(IList<PanFileEntry> files,
            out List<string> fileIds, out List<string> ancestorIds)
        {
            fileIds = new List<string>();
            ancestorIds = new List<string>();
            var seenAnc = new HashSet<string>(StringComparer.Ordinal);
            var seenFile = new HashSet<string>(StringComparer.Ordinal);
            if (files == null)
                return;
            foreach (var f in files)
            {
                if (f == null)
                    continue;
                string[] segs = (f.Fid ?? "").Split(new[] { '/' },
                    StringSplitOptions.RemoveEmptyEntries);
                if (segs.Length == 0)
                    continue;
                if (seenFile.Add(segs[segs.Length - 1]))
                    fileIds.Add(segs[segs.Length - 1]);
                for (int i = 0; i < segs.Length - 1; i++)
                    if (seenAnc.Add(segs[i]))
                        ancestorIds.Add(segs[i]);
            }
        }

        /// <summary>
        /// 从文件详情里挑下载直链：优先 links["application/octet-stream"].url，
        /// 其次 web_content_link。预览/转码地址（medias 等）一律不取——
        /// 那不是原文件，长度与内容都对不上。
        /// </summary>
        public static string PickDownloadUrl(object fileDetail)
        {
            string url = PanJson.AsString(PanJson.GetPath(
                fileDetail, "links", "application/octet-stream", "url"));
            if (string.IsNullOrEmpty(url))
                url = PanJson.AsString(PanJson.Get(fileDetail, "web_content_link"));
            return string.IsNullOrEmpty(url) ? null : url;
        }

        /// <summary>盘 API 的 captcha action 用归一化路径（files/{id} → /drive/v1/files）。</summary>
        public static string PathAction(string method, string path)
        {
            string p = path ?? "";
            int q = p.IndexOf('?');
            if (q >= 0)
                p = p.Substring(0, q);
            if (p.StartsWith("/drive/v1/files/", StringComparison.Ordinal))
                p = "/drive/v1/files";
            if (p.StartsWith("/drive/v1/tasks/", StringComparison.Ordinal))
                p = "/drive/v1/tasks";
            return (method ?? "GET").ToUpperInvariant() + ":" + p;
        }

        // ---------------- 错误中文化 ----------------

        /// <summary>
        /// 把 PikPak 的 error / error_code / error_description 翻成一句中文。
        /// 判据只认结构化错误字与 HTTP 状态；英文原文不透传给用户
        /// （既看不懂，也可能回显账号等敏感信息），未知错误只报错误码。
        /// </summary>
        public static string ChineseError(string error, long errorCode, int httpStatus,
            string fallback)
        {
            string e = (error ?? "").Trim().ToLowerInvariant();
            string fb = string.IsNullOrEmpty(fallback) ? "PikPak 请求失败" : fallback;

            if (e == "captcha_required" || e == "captcha_invalid"
                || e == "captcha_token_invalid")
                return "PikPak 要求人机验证，请稍后重试或更换网络环境（代理出口）后再试";
            if (e == "invalid_grant" || e == "invalid_refresh_token"
                || e == "unauthenticated" || errorCode == 4126 || httpStatus == 401)
                return "PikPak 登录态已失效，请重新登录";
            if (e == "invalid_client")
                return "PikPak 客户端身份不匹配（网页令牌与安卓令牌不能混用），请重新登录";
            if (e.Contains("pass_code") || e.Contains("passcode")
                || e.Contains("password") && e.Contains("share"))
                return "PikPak 分享提取码不正确或需要提取码，请核对后重试";
            if (e.Contains("share") && (e.Contains("not_found") || e.Contains("invalid")
                || e.Contains("expired") || e.Contains("deleted")))
                return "PikPak 分享链接已失效（不存在、已取消或已过期）";
            if (e == "not_found" || httpStatus == 404)
                return "PikPak 目标不存在（文件或分享已被删除）";
            if (httpStatus == 403)
                return "PikPak 拒绝了请求（权限或风控），请确认登录态与代理出口后重试";
            if (httpStatus == 429)
                return "PikPak 请求过于频繁（限流），请稍后再试";
            if (httpStatus >= 500)
                return "PikPak 服务端暂时异常（HTTP " + httpStatus + "），请稍后再试";
            if (e.Contains("quota") || e.Contains("space") || e.Contains("storage"))
                return "PikPak 网盘空间不足，转存失败；请清理网盘后重试";
            if (e.Contains("username") || e.Contains("account")
                || e == "invalid_password" || e.Contains("credential"))
                return "PikPak 账号或密码不正确，请核对后重试";
            if (!string.IsNullOrEmpty(error))
                return fb + "（错误码 " + error.Trim() + "）";
            if (errorCode != 0)
                return fb + "（错误码 " + errorCode + "）";
            if (httpStatus != 0)
                return fb + "（HTTP " + httpStatus + "）";
            return fb;
        }

        /// <summary>从响应体对象构造中文业务异常（code 保留原始 error 字，供分类器判据）。</summary>
        public static QuarkApiException ApiException(object body, int httpStatus, string fallback)
        {
            string error = PanJson.AsString(PanJson.Get(body, "error")) ?? "";
            long errorCode = PanJson.AsLong(PanJson.Get(body, "error_code"));
            string code = !string.IsNullOrEmpty(error) ? error
                : (errorCode != 0 ? errorCode.ToString() : null);
            return new QuarkApiException(
                ChineseError(error, errorCode, httpStatus, fallback),
                code, null, httpStatus != 0 ? (int?)httpStatus : null);
        }

        // ---------------- 登录态分类 ----------------

        // PikPak 明确表示凭据作废的错误字（上游 PanLoginState.PikPakExpiredCodes）。
        private static readonly string[] ExpiredCodes =
        {
            "4126", "unauthenticated", "invalid_grant", "invalid_refresh_token",
        };

        /// <summary>
        /// 登录态分类（与四家同一判据：只有服务端明确拒签才是 Expired；
        /// 网络/超时/限流/验证码一律不判失效，免得用户白重新登录）。
        /// fnOS 共享 <c>PanLoginClassifier</c> 尚无 PikPak 条目，先在此实现；
        /// 宿主接入时建议把本方法上移到 Shared 并让这里转发。
        /// </summary>
        public static PanLoginState ClassifyLoginFailure(Exception ex)
        {
            if (ex == null)
                return PanLoginState.Unknown("PikPak：没有拿到失败原因");
            string msg = ex.Message ?? "";
            var api = ex as QuarkApiException;

            if (ContainsAny(msg, "验证码", "captcha", "人机验证", "风控"))
                return PanLoginState.Unknown("PikPak 要求人机验证，暂时无法判定登录态");
            if (ex is OperationCanceledException
                || ContainsAny(msg, "超时", "timed out", "timeout"))
                return PanLoginState.NetworkUnreachable(
                    "PikPak 校验超时，网络慢或代理出口不通（境外接口需代理可达）");
            if (ex is HttpRequestException || ex is System.Net.WebException
                || ex is System.Net.Sockets.SocketException
                || ex is System.IO.IOException)
                return PanLoginState.NetworkUnreachable(
                    "PikPak 网络异常，连不上服务端（境外接口需代理可达，请检查设置页代理）");

            if (api != null)
            {
                int http = api.HttpStatus ?? 0;
                if (http == 401)
                    return PanLoginState.Expired("PikPak 返回 401：凭据已被服务端拒绝");
                if (http == 429 || http >= 500)
                    return PanLoginState.Unknown(
                        "PikPak 服务端限流或临时故障（HTTP " + http + "）");
                string code = api.Code == null ? "" : api.Code.ToString();
                foreach (string c in ExpiredCodes)
                    if (string.Equals(code, c, StringComparison.OrdinalIgnoreCase))
                        return PanLoginState.Expired("PikPak 错误码 " + code + "：凭据已作废");
            }
            if (ContainsAny(msg, "登录态已失效", "请重新登录", "未登录", "invalid_grant"))
                return PanLoginState.Expired(msg);
            return PanLoginState.Unknown(string.IsNullOrEmpty(msg)
                ? "PikPak 校验失败，原因未知"
                : "PikPak 校验未通过：" + msg);
        }

        private static bool ContainsAny(string s, params string[] markers)
        {
            if (string.IsNullOrEmpty(s))
                return false;
            foreach (string m in markers)
                if (s.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }
    }
}
