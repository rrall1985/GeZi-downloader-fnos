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
//
// 移植自上游 GeZi-downloader v2.5.0 src/GeZi.Providers/Pan115/Pan115Crypto.cs。
// .NET 10 适配：算法本身只用 BigInteger / RandomNumberGenerator，与
// .NET Framework 版无差异，原样保留（含模数前导 0 的注释）。
// 注意加解密不对称：请求用公钥指数加密、响应由服务端私钥签名、客户端
// 再用公钥指数解——本地无法伪造服务端响应，mock 测试走客户端的
// 内部解码接缝（见 Pan115Client 内部构造函数）。

using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace GeZi.Providers.Pan115
{
    /// <summary>115「电脑端」下载接口（proapi.115.com/app/chrome/downurl）的请求/响应加解密。</summary>
    internal static class Pan115Crypto
    {
        private static readonly int[] KeyTable =
        {
            0xf0, 0xe5, 0x69, 0xae, 0xbf, 0xdc, 0xbf, 0x8a,
            0x1a, 0x45, 0xe8, 0xbe, 0x7d, 0xa6, 0x73, 0xb8,
            0xde, 0x8f, 0xe7, 0xc4, 0x45, 0xda, 0x86, 0xc4,
            0x9b, 0x64, 0x8b, 0x14, 0x6a, 0xb4, 0xf1, 0xaa,
            0x38, 0x01, 0x35, 0x9e, 0x26, 0x69, 0x2c, 0x86,
            0x00, 0x6b, 0x4f, 0xa5, 0x36, 0x34, 0x62, 0xa6,
            0x2a, 0x96, 0x68, 0x18, 0xf2, 0x4a, 0xfd, 0xbd,
            0x6b, 0x97, 0x8f, 0x4d, 0x8f, 0x89, 0x13, 0xb7,
            0x6c, 0x8e, 0x93, 0xed, 0x0e, 0x0d, 0x48, 0x3e,
            0xd7, 0x2f, 0x88, 0xd8, 0xfe, 0xfe, 0x7e, 0x86,
            0x50, 0x95, 0x4f, 0xd1, 0xeb, 0x83, 0x26, 0x34,
            0xdb, 0x66, 0x7b, 0x9c, 0x7e, 0x9d, 0x7a, 0x81,
            0x32, 0xea, 0xb6, 0x33, 0xde, 0x3a, 0xa9, 0x59,
            0x34, 0x66, 0x3b, 0xaa, 0xba, 0x81, 0x60, 0x48,
            0xb9, 0xd5, 0x81, 0x9c, 0xf8, 0x6c, 0x84, 0x77,
            0xff, 0x54, 0x78, 0x26, 0x5f, 0xbe, 0xe8, 0x1e,
            0x36, 0x9f, 0x34, 0x80, 0x5c, 0x45, 0x2c, 0x9b,
            0x76, 0xd5, 0x1b, 0x8f, 0xcc, 0xc3, 0xb8, 0xf5,
        };

        private static readonly byte[] LongKey =
        {
            0x78, 0x06, 0xad, 0x4c, 0x33, 0x86, 0x5d, 0x18, 0x4c, 0x01, 0x3f, 0x46,
        };

        // 注意：BigInteger.Parse(HexNumber) 把最高位为 1 的十六进制串当负数（补码），
        // 模数首字节 0x86 会被解析成负数导致 ModPow 结果全错（115 返回 50001）。前导 "0" 保证正数。
        private static readonly BigInteger Modulus = BigInteger.Parse(
            "08686980c0f5a24c4b9d43020cd2c22703ff3f450756529058b1cf88f09b86021"
            + "36477198a6e2683149659bd122c33592fdb5ad47944ad1ea4d36c6b172aad633"
            + "8c3bb6ac6227502d010993ac967d1aef00f0c8e038de2e4d3bc2ec368af2e9f1"
            + "0a6f1eda4f7262f136420c07c331b871bf139f74f3010e3c4fe57df3afb71683",
            System.Globalization.NumberStyles.HexNumber);

        private static readonly BigInteger Exponent = new BigInteger(0x10001);

        private const int RsaEncodeBlock = 117;
        private const int RsaBlock = 128;

        public static byte[] NewKey()
        {
            var key = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(key);
            return key;
        }

        public static string Encode(string payload, byte[] key)
        {
            if (key == null || key.Length != 16)
                throw new ArgumentException("115 加密 key 必须 16 字节");
            var body = Encoding.UTF8.GetBytes(payload ?? "");
            SymmetricEncode(body, key);
            var plain = new byte[16 + body.Length];
            Buffer.BlockCopy(key, 0, plain, 0, 16);
            Buffer.BlockCopy(body, 0, plain, 16, body.Length);
            return Convert.ToBase64String(RsaEncrypt(plain));
        }

        public static string Decode(string data, byte[] key)
        {
            if (key == null || key.Length != 16)
                throw new ArgumentException("115 加密 key 必须 16 字节");
            var decrypted = RsaDecrypt(Convert.FromBase64String(data ?? ""));
            if (decrypted.Length <= 16)
                throw new InvalidOperationException("115 下载响应长度无效");
            var salt = new byte[16];
            Buffer.BlockCopy(decrypted, 0, salt, 0, 16);
            var body = new byte[decrypted.Length - 16];
            Buffer.BlockCopy(decrypted, 16, body, 0, body.Length);
            SymmetricDecode(body, key, salt);
            return Encoding.UTF8.GetString(body);
        }

        internal static void SymmetricEncode(byte[] data, byte[] key)
        {
            XorTransform(data, DeriveKey(key, 4));
            Array.Reverse(data);
            XorTransform(data, LongKey);
        }

        internal static void SymmetricDecode(byte[] data, byte[] key, byte[] salt)
        {
            XorTransform(data, DeriveKey(salt, 12));
            Array.Reverse(data);
            XorTransform(data, DeriveKey(key, 4));
        }

        private static byte[] DeriveKey(byte[] seed, int size)
        {
            var output = new byte[size];
            for (int i = 0; i < size; i++)
            {
                int left = KeyTable[size * i];
                int right = KeyTable[size * (size - 1 - i)];
                output[i] = (byte)(((seed[i % seed.Length] + left) & 0xff) ^ right);
            }
            return output;
        }

        private static void XorTransform(byte[] data, byte[] key)
        {
            int offset = data.Length % 4;
            for (int i = 0; i < offset; i++)
                data[i] = (byte)(data[i] ^ key[i % key.Length]);
            for (int i = offset; i < data.Length; i++)
                data[i] = (byte)(data[i] ^ key[(i - offset) % key.Length]);
        }

        private static byte[] RsaEncrypt(byte[] input)
        {
            var output = new List<byte>();
            int offset = 0;
            while (offset < input.Length)
            {
                int size = Math.Min(RsaEncodeBlock, input.Length - offset);
                var block = new byte[RsaBlock];
                for (int i = 0; i < block.Length; i++) block[i] = 0xff;
                block[0] = 0;
                block[1] = 2;
                int separator = RsaBlock - size - 1;
                block[separator] = 0;
                Buffer.BlockCopy(input, offset, block, separator + 1, size);
                output.AddRange(ToFixedLength(BigInteger.ModPow(FromBigEndian(block), Exponent, Modulus)));
                offset += size;
            }
            return output.ToArray();
        }

        private static byte[] RsaDecrypt(byte[] input)
        {
            var output = new List<byte>();
            int offset = 0;
            while (offset < input.Length)
            {
                int size = Math.Min(RsaBlock, input.Length - offset);
                var block = new byte[size];
                Buffer.BlockCopy(input, offset, block, 0, size);
                var plain = ToFixedLength(BigInteger.ModPow(FromBigEndian(block), Exponent, Modulus));
                int start = -1;
                for (int i = 2; i < plain.Length; i++)
                {
                    if (plain[i] == 0) { start = i + 1; break; }
                }
                if (start < 1 || start >= plain.Length)
                    throw new InvalidOperationException("115 加密响应填充无效");
                for (int i = start; i < plain.Length; i++)
                    output.Add(plain[i]);
                offset += size;
            }
            return output.ToArray();
        }

        private static BigInteger FromBigEndian(byte[] big)
        {
            // BigInteger(byte[]) 按小端读；这里显式反转并补一个 0 字节保证正数（对应 YunX BigInteger(1, block)）。
            var le = new byte[big.Length + 1];
            for (int i = 0; i < big.Length; i++)
                le[i] = big[big.Length - 1 - i];
            return new BigInteger(le);
        }

        private static byte[] ToFixedLength(BigInteger value)
        {
            // BigInteger.ToByteArray() 是小端；115 协议按大端 128 字节分块。
            var le = value.ToByteArray();
            var big = new byte[le.Length];
            for (int i = 0; i < le.Length; i++)
                big[i] = le[le.Length - 1 - i];
            var output = new byte[RsaBlock];
            if (big.Length >= RsaBlock)
                Buffer.BlockCopy(big, big.Length - RsaBlock, output, 0, RsaBlock);
            else
                Buffer.BlockCopy(big, 0, output, RsaBlock - big.Length, big.Length);
            return output;
        }
    }
}
