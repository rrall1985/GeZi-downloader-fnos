// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// SPDX-License-Identifier: AGPL-3.0-or-later
//
// 移植自上游 GeZi-downloader v2.5.0 的 C139 Provider，适配 fnOS/.NET 10。

using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace GeZi.Providers.C139
{
    /// <summary>139 的 mcloud-sign 签名与分享通道 AES 信封。</summary>
    public static class C139Crypto
    {
        /// <summary>JS encodeURIComponent 语义：空格编 %20（不是 +），且 !</summary>
        public static string JsEncode(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            var sb = new StringBuilder(s.Length * 3);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                    || c == '-' || c == '_' || c == '.' || c == '!' || c == '~'
                    || c == '*' || c == '\'' || c == '(' || c == ')')
                {
                    sb.Append(c);
                    continue;
                }
                // 代理对要合起来编，否则 UTF-8 字节序错。
                string unit;
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    unit = new string(new[] { c, s[i + 1] });
                    i++;
                }
                else
                {
                    unit = c.ToString();
                }
                foreach (byte b in Encoding.UTF8.GetBytes(unit))
                    sb.Append('%').Append(b.ToString("X2"));
            }
            return sb.ToString();
        }

        /// <summary>按字符 ASCII 升序排序（签名第一步）。</summary>
        public static string SortChars(string s)
        {
            if (string.IsNullOrEmpty(s))
                return "";
            char[] arr = s.ToCharArray();
            Array.Sort(arr);
            return new string(arr);
        }

        public static string Md5Hex(string s)
        {
            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
                var sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                    sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        /// <summary>sign = MD5( MD5(base64(utf8(排序后的编码body))) + MD5(timestamp + ":" + random) )，大写。</summary>
        public static string Sign(string plainBody, string timestamp, string random)
        {
            string sorted = SortChars(JsEncode(plainBody));
            string m1 = Md5Hex(Convert.ToBase64String(Encoding.UTF8.GetBytes(sorted)));
            string m2 = Md5Hex((timestamp ?? "") + ":" + (random ?? ""));
            return Md5Hex(m1 + m2).ToUpperInvariant();
        }

        /// <summary>头值形态："yyyy-MM-dd HH:mm:ss,random,SIGN"。</summary>
        public static string SignHeader(string plainBody, DateTime beijingNow, string random)
        {
            string ts = beijingNow.ToString("yyyy-MM-dd HH:mm:ss");
            return ts + "," + random + "," + Sign(plainBody, ts, random);
        }

        /// <summary>16 位随机串（十六进制字母表是参考全字母表的子集，服务端只校长度/字符族）。</summary>
        public static string NewRandom16()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 16);
        }

        /// <summary>分享请求体：base64( 随机IV(16B) ‖ AES-CBC-PKCS7(明文UTF8) )。</summary>
        public static string EncryptShare(string plain)
        {
            using (var aes = Aes.Create())
            {
                aes.GenerateIV();
                return EncryptShareWithIv(plain, aes.IV);
            }
        }

        /// <summary>固定 IV 的分享加密（自检向量用；生产走随机 IV 的 <see cref="EncryptShare"/>）。</summary>
        internal static string EncryptShareWithIv(string plain, byte[] iv)
        {
            if (iv == null || iv.Length != 16)
                throw new ArgumentException("IV 必须是 16 字节", "iv");
            byte[] plainBytes = Encoding.UTF8.GetBytes(plain ?? "");
            using (var aes = Aes.Create())
            {
                aes.Key = Encoding.ASCII.GetBytes(C139Constants.ShareAesKey);
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.IV = iv;
                byte[] cipher;
                using (var enc = aes.CreateEncryptor())
                    cipher = enc.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
                byte[] outp = new byte[iv.Length + cipher.Length];
                Buffer.BlockCopy(iv, 0, outp, 0, iv.Length);
                Buffer.BlockCopy(cipher, 0, outp, iv.Length, cipher.Length);
                return Convert.ToBase64String(outp);
            }
        }

        /// <summary>分享响应解密；解出后若 gzip 魔数 1f 8b 先解压。</summary>
        public static string DecryptShare(string payload)
        {
            try
            {
                if (string.IsNullOrEmpty(payload))
                    return null;
                byte[] raw = Convert.FromBase64String(payload.Trim());
                if (raw.Length < 17)
                    return null;
                byte[] iv = new byte[16];
                Buffer.BlockCopy(raw, 0, iv, 0, 16);
                byte[] cipher = new byte[raw.Length - 16];
                Buffer.BlockCopy(raw, 16, cipher, 0, cipher.Length);
                byte[] plain;
                using (var aes = Aes.Create())
                {
                    aes.Key = Encoding.ASCII.GetBytes(C139Constants.ShareAesKey);
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.IV = iv;
                    using (var dec = aes.CreateDecryptor())
                        plain = dec.TransformFinalBlock(cipher, 0, cipher.Length);
                }
                if (plain.Length >= 2 && plain[0] == 0x1f && plain[1] == 0x8b)
                {
                    using (var ms = new MemoryStream(plain))
                    using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                    using (var outMs = new MemoryStream())
                    {
                        gz.CopyTo(outMs);
                        plain = outMs.ToArray();
                    }
                }
                return Encoding.UTF8.GetString(plain);
            }
            catch
            {
                // 网关可能明文透传或包格式变动：返回 null 让调用方走明文兜底。
                return null;
            }
        }
    }
}