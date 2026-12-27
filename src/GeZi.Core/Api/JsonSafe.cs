// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Globalization;
using System.Text.Json;

namespace GeZi.Core.Api
{
    /// <summary>
    /// JsonElement 安全取值：字段缺失 / null / 类型不符一律回默认值，绝不抛。
    /// <para>
    /// 🚨 为什么必须有这一层（0.0.6 真机 bug）：<c>JsonElement.TryGetInt64</c>
    /// 并不是「取不到就返回 false」——值不是 Number 时它直接抛
    /// <see cref="InvalidOperationException"/>（"The requested operation
    /// requires an element of type 'Number', but the target element has
    /// type 'Null'."）。夸克某些条目（子文件夹里的 .img 等）的 size 字段
    /// 就是 null，前端原样回传后 drive/download 入参解析当场抛英文异常
    /// 刷到界面上。GetString 对 Number 同理。
    /// </para>
    /// <para>
    /// 兼容形态：Number（整数/浮点）、字符串数字（"123" / "1.5"）、
    /// bool（数值语境 1/0、字符串语境 "true"/"false"）。
    /// 其余（null / 对象 / 数组 / 缺失）回默认值。
    /// </para>
    /// </summary>
    public static class JsonSafe
    {
        /// <summary>取数值字段为 long；取不到回 <paramref name="fallback"/>。</summary>
        public static long GetInt64(JsonElement obj, string name, long fallback = 0)
        {
            JsonElement v;
            if (!TryGet(obj, name, out v))
                return fallback;
            return ToInt64(v, fallback);
        }

        /// <summary>取数值字段为 int（夹到 int 范围）；取不到回 <paramref name="fallback"/>。</summary>
        public static int GetInt32(JsonElement obj, string name, int fallback = 0)
        {
            long n = GetInt64(obj, name, fallback);
            if (n > int.MaxValue) return int.MaxValue;
            if (n < int.MinValue) return int.MinValue;
            return (int)n;
        }

        /// <summary>取数值字段为 double；取不到回 <paramref name="fallback"/>。</summary>
        public static double GetDouble(JsonElement obj, string name, double fallback = 0)
        {
            JsonElement v;
            if (!TryGet(obj, name, out v))
                return fallback;
            switch (v.ValueKind)
            {
                case JsonValueKind.Number:
                    double d;
                    return v.TryGetDouble(out d) ? d : fallback;
                case JsonValueKind.String:
                    double parsed;
                    return double.TryParse(v.GetString(), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
                case JsonValueKind.True:
                    return 1;
                case JsonValueKind.False:
                    return 0;
                default:
                    return fallback;
            }
        }

        /// <summary>
        /// 取字符串字段；Number 回原文、bool 回 "true"/"false"，
        /// null / 对象 / 数组 / 缺失回空串。
        /// </summary>
        public static string GetString(JsonElement obj, string name)
        {
            JsonElement v;
            if (!TryGet(obj, name, out v))
                return "";
            switch (v.ValueKind)
            {
                case JsonValueKind.String:
                    return v.GetString() ?? "";
                case JsonValueKind.Number:
                    return v.GetRawText();
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
                default:
                    return "";
            }
        }

        /// <summary>取 bool 字段；字符串 "true"/数值非零也认，其余回 <paramref name="fallback"/>。</summary>
        public static bool GetBool(JsonElement obj, string name, bool fallback = false)
        {
            JsonElement v;
            if (!TryGet(obj, name, out v))
                return fallback;
            switch (v.ValueKind)
            {
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Number:
                    return ToInt64(v, 0) != 0;
                case JsonValueKind.String:
                    string s = v.GetString();
                    if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase))
                        return true;
                    if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase))
                        return false;
                    long n;
                    return long.TryParse(s, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out n) && n != 0;
                default:
                    return fallback;
            }
        }

        private static bool TryGet(JsonElement obj, string name, out JsonElement value)
        {
            value = default(JsonElement);
            return obj.ValueKind == JsonValueKind.Object
                && !string.IsNullOrEmpty(name)
                && obj.TryGetProperty(name, out value);
        }

        private static long ToInt64(JsonElement v, long fallback)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Number:
                    long l;
                    if (v.TryGetInt64(out l))
                        return l;
                    double d;
                    return v.TryGetDouble(out d) ? (long)d : fallback;
                case JsonValueKind.String:
                    string s = v.GetString();
                    long parsed;
                    if (long.TryParse(s, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out parsed))
                        return parsed;
                    double pd;
                    return double.TryParse(s, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out pd) ? (long)pd : fallback;
                case JsonValueKind.True:
                    return 1;
                case JsonValueKind.False:
                    return 0;
                default:
                    return fallback;
            }
        }
    }
}
