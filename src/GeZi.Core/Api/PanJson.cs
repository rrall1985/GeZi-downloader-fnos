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
using System.Globalization;
using System.Text.Json;

namespace GeZi.Core.Api
{
    /// <summary>
    /// 各网盘 JSON 响应的通用取值工具（Linux/.NET 8 版）。
    /// <para>
    /// 用 <see cref="System.Text.Json"/> 替代 .NET Framework 的 JavaScriptSerializer，
    /// 但保持完全一致的返回形状：<c>Dictionary&lt;string, object&gt;</c> / <c>object[]</c>
    /// / 基础类型，让上层四家网盘客户端代码无需改动。
    /// </para>
    /// </summary>
    /// <remarks>
    /// 数值字段一律走 <see cref="AsLong"/>/<see cref="AsInt"/>（null/缺失回 0）；
    /// 直接对 JsonElement 调 TryGetInt64 在值非 Number 时会抛异常，
    /// JsonElement 场景用 <see cref="JsonSafe"/>。
    /// </remarks>
    public static class PanJson
    {
        private static readonly JsonSerializerOptions SerializeOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
        };

        public static object Deserialize(string json)
        {
            if (string.IsNullOrEmpty(json))
                return null;
            try
            {
                using (var doc = JsonDocument.Parse(json))
                    return ConvertElement(doc.RootElement);
            }
            catch
            {
                return null;
            }
        }

        private static object ConvertElement(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var prop in el.EnumerateObject())
                        dict[prop.Name] = ConvertElement(prop.Value);
                    return dict;
                case JsonValueKind.Array:
                    var list = new List<object>();
                    foreach (var item in el.EnumerateArray())
                        list.Add(ConvertElement(item));
                    return list.ToArray();
                case JsonValueKind.String:
                    return el.GetString();
                case JsonValueKind.Number:
                    if (el.TryGetInt64(out long l))
                        return l <= int.MaxValue && l >= int.MinValue ? (object)(int)l : l;
                    if (el.TryGetDecimal(out decimal m))
                        return m;
                    return el.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                default:
                    return null;
            }
        }

        public static string Serialize(object o)
        {
            return JsonSerializer.Serialize(o, SerializeOptions);
        }

        public static Dictionary<string, object> AsDict(object o)
        {
            return o as Dictionary<string, object>;
        }

        public static object[] AsArray(object o)
        {
            return o as object[];
        }

        public static object Get(Dictionary<string, object> d, string key)
        {
            if (d == null || key == null)
                return null;
            object v;
            return d.TryGetValue(key, out v) ? v : null;
        }

        /// <summary>同上，但直接接受任意对象（不是字典时返回 null）。</summary>
        public static object Get(object o, string key)
        {
            return Get(AsDict(o), key);
        }

        /// <summary>按路径逐层取值：GetPath(dict, "data", "list")。</summary>
        public static object GetPath(object root, params string[] path)
        {
            object cur = root;
            foreach (var key in path)
            {
                cur = Get(AsDict(cur), key);
                if (cur == null)
                    return null;
            }
            return cur;
        }

        public static string AsString(object o)
        {
            if (o == null)
                return null;
            var s = o as string;
            if (s != null)
                return s;
            if (o is bool)
                return (bool)o ? "true" : "false";
            return Convert.ToString(o, CultureInfo.InvariantCulture);
        }

        public static long AsLong(object o)
        {
            if (o == null)
                return 0;
            if (o is long)
                return (long)o;
            if (o is int)
                return (int)o;
            if (o is double)
                return (long)(double)o;
            if (o is decimal)
                return (long)(decimal)o;
            if (o is float)
                return (long)(float)o;
            if (o is bool)
                return (bool)o ? 1 : 0;
            long parsed;
            if (long.TryParse(AsString(o), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                return parsed;
            double parsedDouble;
            if (double.TryParse(AsString(o), NumberStyles.Float, CultureInfo.InvariantCulture, out parsedDouble))
                return (long)parsedDouble;
            return 0;
        }

        public static int AsInt(object o)
        {
            var v = AsLong(o);
            if (v > int.MaxValue) return int.MaxValue;
            if (v < int.MinValue) return int.MinValue;
            return (int)v;
        }

        public static bool AsBool(object o)
        {
            if (o is bool)
                return (bool)o;
            var v = AsLong(o);
            return v != 0;
        }
    }
}
