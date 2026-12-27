// GeZi Web — 鸽子下载 Linux / 飞牛 fnOS 版
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Linq;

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
    }
}
