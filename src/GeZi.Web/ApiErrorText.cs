// GeZi Web — 鸽子下载 Linux / 飞牛 fnOS 版
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace GeZi.Web
{
    /// <summary>
    /// API 错误信息中文化：已有中文业务错误原样透传（脱敏后），
    /// 英文内部异常映射为中文提示，绝不把框架英文原文刷到前端红条。
    /// 异常细节由调用方记日志（WebLog，写入时脱敏）。
    /// </summary>
    public static class ApiErrorText
    {
        /// <summary>内部异常的统一中文提示。</summary>
        public const string GenericMessage = "操作失败，请重试；如反复出现，请查看日志";

        public static string Friendly(Exception ex)
        {
            string msg = ex != null ? ex.Message ?? "" : "";
            bool hasChinese = msg.Any(c => c >= '\u4e00' && c <= '\u9fff');
            return hasChinese ? WebLog.RedactExtra(msg) : GenericMessage;
        }

        private static readonly Regex HttpCodeInMessage =
            new Regex(@"\bHTTP\s+(\d{3})\b", RegexOptions.Compiled);

        /// <summary>
        /// 下载任务错误中文化：探测/分片失败是带 StatusCode 的
        /// HttpRequestException（消息形如「HTTP 412 Precondition Failed」），
        /// 此前 Web 层把英文原文直接甩到任务行。按状态码给中文说明+建议，
        /// 文案保留状态码供日志排查；非 HTTP 错误走 Friendly 兜底。
        /// </summary>
        public static string DownloadError(Exception ex)
        {
            int? code = ExtractHttpStatus(ex);
            if (code.HasValue)
                return HttpStatusText(code.Value);
            return Friendly(ex);
        }

        /// <summary>HTTP 状态码 → 中文说明+建议（保留状态码）。</summary>
        public static string HttpStatusText(int code)
        {
            switch (code)
            {
                case 400:
                    return "HTTP 400：请求不被服务端接受，请重新取链后重试";
                case 401:
                    return "HTTP 401：登录态失效或直链无权限，请重新登录后重试";
                case 403:
                    return "HTTP 403：直链已失效或被服务端拒绝，可能登录态失效或直链过期，请重新登录后重试";
                case 404:
                case 410:
                    return "HTTP " + code + "：文件在服务器上已不存在，或分享已失效";
                case 408:
                    return "HTTP 408：请求超时，请稍后重试";
                case 412:
                    return "HTTP 412：直链校验未通过，可能登录态失效，请重新登录后重试";
                case 416:
                    return "HTTP 416：续传区间不被服务端接受，请删除任务后重新下载";
                case 429:
                    return "HTTP 429：请求过于频繁被限流，请稍后重试或降低并发连接数";
                default:
                    if (code >= 500)
                        return "HTTP " + code + "：下载服务器暂时异常，请稍后重试";
                    if (code >= 400)
                        return "HTTP " + code + "：下载请求被服务端拒绝，请重新取链后重试";
                    return GenericMessage;
            }
        }

        private static int? ExtractHttpStatus(Exception ex)
        {
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                var hre = cur as HttpRequestException;
                if (hre != null && hre.StatusCode.HasValue)
                    return (int)hre.StatusCode.Value;
                var we = cur as WebException;
                var resp = we != null ? we.Response as HttpWebResponse : null;
                if (resp != null)
                    return (int)resp.StatusCode;
                var agg = cur as AggregateException;
                if (agg != null)
                {
                    foreach (var inner in agg.InnerExceptions)
                    {
                        int? nested = ExtractHttpStatus(inner);
                        if (nested.HasValue) return nested;
                    }
                }
            }
            // 兜底：异常被包装后只剩消息里的「HTTP 412」字样
            string msg = ex != null ? ex.Message ?? "" : "";
            var m = HttpCodeInMessage.Match(msg);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed)
                && parsed >= 400)
                return parsed;
            return null;
        }
    }
}
