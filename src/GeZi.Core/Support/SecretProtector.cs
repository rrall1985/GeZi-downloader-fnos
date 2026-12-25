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
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 用 AES-256-GCM 加密/解密本地敏感字符串（Linux 版，取代 Windows DPAPI）。
    ///
    /// 设计要点：
    /// - 密钥来自独立文件 <c>secret.key</c>（32 字节随机数，权限 0600），
    ///   优先放在 <c>$TRIM_PKGVAR</c>（飞牛应用持久数据目录），否则
    ///   <c>$HOME/.local/share/GeZi</c>；也可通过 <c>GEZI_SECRET_KEY</c> 指定路径。
    /// - 密文以 "enc:v1:" 前缀标记，与原版保持一致的识别与迁移语义。
    /// - 加密失败必须 fail-closed：宁可不保存，也不能把明文 Cookie 写进配置。
    /// </summary>
    public static class SecretProtector
    {
        /// <summary>加密失败。调用方应拒绝保存并提示用户，而不是落明文。</summary>
        public sealed class SecretProtectionException : Exception
        {
            public SecretProtectionException(string message, Exception inner)
                : base(message, inner) { }
        }

        private const string Prefix = "enc:v1:";
        private static readonly byte[] LegacyEntropy = Encoding.UTF8.GetBytes("GeZi.Downloader.Cookie.v1");

        private static readonly object EntropyLock = new object();
        private static byte[] _entropy;
        private static string _entropyPath;

        [DllImport("libc", SetLastError = true)]
        private static extern int chmod(string pathname, uint mode);

        /// <summary>独立密钥文件路径。</summary>
        public static string EntropyFilePath
        {
            get
            {
                if (_entropyPath != null)
                    return _entropyPath;

                string envKey = Environment.GetEnvironmentVariable("GEZI_SECRET_KEY");
                if (!string.IsNullOrWhiteSpace(envKey))
                {
                    _entropyPath = envKey;
                    return _entropyPath;
                }

                string dir = Environment.GetEnvironmentVariable("TRIM_PKGVAR");
                if (string.IsNullOrWhiteSpace(dir))
                    dir = Environment.GetEnvironmentVariable("GEZI_STATE_DIR");
                if (string.IsNullOrWhiteSpace(dir))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    dir = Path.Combine(home, ".local", "share", "GeZi");
                }
                _entropyPath = Path.Combine(dir, "secret.key");
                return _entropyPath;
            }
        }

        /// <summary>是否已加密（带我们的前缀标记）。</summary>
        public static bool IsProtected(string value)
            => !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

        public static string ProtectField(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return plain;
            if (IsProtected(plain)) return plain;

            string hit;
            if (TryMemo(MemoPlainToCipher, plain, out hit))
                return hit;

            string cipher = Protect(plain);
            PutMemo(MemoPlainToCipher, plain, cipher);
            return cipher;
        }

        public static string UnprotectField(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return stored;

            string hit;
            if (TryMemo(MemoCipherToPlain, stored, out hit))
                return hit;

            string plain = Unprotect(stored);
            if (!string.IsNullOrEmpty(plain))
                PutMemo(MemoCipherToPlain, stored, plain);
            return plain;
        }

        private const int MaxMemoEntries = 4096;
        private static readonly object MemoLock = new object();
        private static readonly Dictionary<string, string> MemoPlainToCipher =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly Dictionary<string, string> MemoCipherToPlain =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private static bool TryMemo(Dictionary<string, string> memo, string key, out string value)
        {
            lock (MemoLock) { return memo.TryGetValue(key, out value); }
        }

        private static void PutMemo(Dictionary<string, string> memo, string key, string value)
        {
            lock (MemoLock)
            {
                if (memo.Count >= MaxMemoEntries) memo.Clear();
                memo[key] = value;
            }
        }

        public static void ClearFieldCache()
        {
            lock (MemoLock)
            {
                MemoPlainToCipher.Clear();
                MemoCipherToPlain.Clear();
            }
        }

        /// <summary>诊断出口，由 App 启动时接到 GeZi.log。</summary>
        public static Action<string> DiagSink { get; set; }

        private static byte[] GetEntropy()
        {
            if (_entropy != null) return _entropy;
            lock (EntropyLock)
            {
                if (_entropy != null) return _entropy;
                _entropy = LoadOrCreateEntropy();
                return _entropy;
            }
        }

        private static byte[] LoadOrCreateEntropy()
        {
            string path = EntropyFilePath;
            bool exists;
            try { exists = File.Exists(path); }
            catch { exists = true; }

            if (exists)
            {
                try
                {
                    byte[] existing = File.ReadAllBytes(path);
                    if (existing != null && existing.Length >= 32)
                        return existing;
                }
                catch { /* 不覆盖既有密钥 */ }

                try
                {
                    DiagSink?.Invoke("[密钥] 独立密钥文件不可读或长度不足，已退回内置熵（" + path + "）");
                }
                catch { }
                return LegacyEntropy;
            }

            try
            {
                byte[] fresh = new byte[32];
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(fresh);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(path, fresh);
                HardenAcl(path);
                return fresh;
            }
            catch
            {
                return LegacyEntropy;
            }
        }

        private static void HardenAcl(string path)
        {
            try { chmod(path, 0x180); }  // 0600
            catch { }
        }

        private static byte[] DeriveKey(byte[] entropy)
        {
            using (var sha = SHA256.Create())
                return sha.ComputeHash(entropy);
        }

        public static string Protect(string plain)
        {
            if (string.IsNullOrEmpty(plain)) return "";
            if (IsProtected(plain)) return plain;

            try
            {
                byte[] raw = Encoding.UTF8.GetBytes(plain);
                byte[] key = DeriveKey(GetEntropy());
                byte[] nonce = new byte[12];
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(nonce);

                byte[] cipher = new byte[raw.Length];
                byte[] tag = new byte[16];
                using (var aes = new AesGcm(key, 16))
                    aes.Encrypt(nonce, raw, cipher, tag);

                byte[] packed = new byte[nonce.Length + cipher.Length + tag.Length];
                Buffer.BlockCopy(nonce, 0, packed, 0, nonce.Length);
                Buffer.BlockCopy(cipher, 0, packed, nonce.Length, cipher.Length);
                Buffer.BlockCopy(tag, 0, packed, nonce.Length + cipher.Length, tag.Length);
                return Prefix + Convert.ToBase64String(packed);
            }
            catch (Exception ex)
            {
                throw new SecretProtectionException("AES-GCM 加密失败，已拒绝保存明文", ex);
            }
        }

        public static string Unprotect(string stored)
        {
            if (string.IsNullOrEmpty(stored)) return "";
            if (!IsProtected(stored)) return stored;

            byte[] packed;
            try { packed = Convert.FromBase64String(stored.Substring(Prefix.Length)); }
            catch { return ""; }

            if (packed.Length < 12 + 16) return "";

            byte[] current = GetEntropy();
            byte[] raw;
            if (TryUnprotect(packed, current, out raw))
                return Encoding.UTF8.GetString(raw);
            if (!ReferenceEquals(current, LegacyEntropy) && TryUnprotect(packed, LegacyEntropy, out raw))
                return Encoding.UTF8.GetString(raw);
            return "";
        }

        private static bool TryUnprotect(byte[] packed, byte[] entropy, out byte[] raw)
        {
            raw = null;
            try
            {
                byte[] key = DeriveKey(entropy);
                byte[] nonce = new byte[12];
                byte[] tag = new byte[16];
                int cipherLen = packed.Length - 12 - 16;
                byte[] cipher = new byte[cipherLen];
                Buffer.BlockCopy(packed, 0, nonce, 0, 12);
                Buffer.BlockCopy(packed, 12, cipher, 0, cipherLen);
                Buffer.BlockCopy(packed, 12 + cipherLen, tag, 0, 16);

                raw = new byte[cipherLen];
                using (var aes = new AesGcm(key, 16))
                    aes.Decrypt(nonce, cipher, tag, raw);
                return true;
            }
            catch
            {
                raw = null;
                return false;
            }
        }
    }
}
