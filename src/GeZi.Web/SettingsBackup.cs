// GeZi Web — 设置/账号/任务备份加密包（0.0.11）
// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GeZi.Web;

/// <summary>
/// 备份包加解密：口令 → PBKDF2-HMAC-SHA256 派生 AES-256 密钥 →
/// AES-GCM 加密整个载荷 JSON（设置 + 账号凭据 + 任务记录）。
///
/// <para>
/// 安全口径：
/// · 导出文件里**没有任何明文凭据**（信封只有 magic/版本/KDF 参数/
///   盐/nonce/密文，全部 base64）；
/// · 用户口令只在请求处理期间存在于内存，不落盘、不进日志、
///   不进异常消息；派生密钥用完清零；
/// · AAD 绑定 magic+版本，信封头被篡改也会解密失败；
/// · 导入先验 magic 与版本（版本过新明确拒绝并提示升级），
///   口令错误与文件损坏统一报「口令不正确或备份文件已损坏」，
///   不泄露区分信息。
/// </para>
/// </summary>
public static class SettingsBackup
{
    public const string Magic = "GEZI-BACKUP";
    public const int CurrentVersion = 1;
    public const int Iterations = 210_000;
    public const int MinPasswordLength = 8;

    private static byte[] Aad(int version)
        => Encoding.UTF8.GetBytes(Magic + ":" + version);

    /// <summary>把载荷 JSON 加密成信封 JSON 文本（导出文件内容）。</summary>
    public static string Encrypt(string payloadJson, string password)
    {
        if (string.IsNullOrEmpty(payloadJson))
            throw new ArgumentException("备份内容为空");
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            throw new ArgumentException(
                $"备份口令至少 {MinPasswordLength} 位（凭据都在包里，请用强口令）");

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] plain = Encoding.UTF8.GetBytes(payloadJson);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        byte[] key = DeriveKey(password, salt, Iterations);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag, Aad(CurrentVersion));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }
        byte[] packed = new byte[cipher.Length + tag.Length];
        Buffer.BlockCopy(cipher, 0, packed, 0, cipher.Length);
        Buffer.BlockCopy(tag, 0, packed, cipher.Length, tag.Length);

        return JsonSerializer.Serialize(new
        {
            magic = Magic,
            version = CurrentVersion,
            kdf = "PBKDF2-HMAC-SHA256",
            iterations = Iterations,
            salt = Convert.ToBase64String(salt),
            nonce = Convert.ToBase64String(nonce),
            cipher = Convert.ToBase64String(packed),
        }, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// 解密信封文本为载荷 JSON。格式/版本/口令问题抛 ArgumentException
    /// （消息可直接给前端，不含口令与凭据）。
    /// </summary>
    public static string Decrypt(string envelopeText, string password)
    {
        if (string.IsNullOrWhiteSpace(envelopeText))
            throw new ArgumentException("备份文件内容为空");
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("请输入备份口令");

        JsonDocument doc;
        try { doc = JsonDocument.Parse(envelopeText); }
        catch { throw new ArgumentException("不是有效的备份文件（JSON 解析失败）"); }
        using (doc)
        {
            var root = doc.RootElement;
            string magic = GetStr(root, "magic");
            if (magic != Magic)
                throw new ArgumentException("不是鸽子下载的备份文件");
            int version = root.TryGetProperty("version", out var vEl)
                && vEl.ValueKind == JsonValueKind.Number
                && vEl.TryGetInt32(out int v) ? v : 0;
            if (version < 1)
                throw new ArgumentException("备份文件版本信息缺失或已损坏");
            if (version > CurrentVersion)
                throw new ArgumentException(
                    $"备份文件版本 v{version} 比当前应用支持的 v{CurrentVersion} 新，请先升级应用再导入");
            string kdf = GetStr(root, "kdf");
            if (kdf != "PBKDF2-HMAC-SHA256")
                throw new ArgumentException("备份文件使用了不支持的密钥派生方式");
            int iterations = root.TryGetProperty("iterations", out var iEl)
                && iEl.ValueKind == JsonValueKind.Number
                && iEl.TryGetInt32(out int it) ? it : 0;
            if (iterations < 10_000 || iterations > 2_000_000)
                throw new ArgumentException("备份文件 KDF 参数不合法");

            byte[] salt, nonce, packed;
            try
            {
                salt = Convert.FromBase64String(GetStr(root, "salt"));
                nonce = Convert.FromBase64String(GetStr(root, "nonce"));
                packed = Convert.FromBase64String(GetStr(root, "cipher"));
            }
            catch
            {
                throw new ArgumentException("备份文件已损坏（编码错误）");
            }
            if (salt.Length < 8 || nonce.Length != 12 || packed.Length < 16)
                throw new ArgumentException("备份文件已损坏（参数长度错误）");

            int cipherLen = packed.Length - 16;
            byte[] cipher = new byte[cipherLen];
            byte[] tag = new byte[16];
            Buffer.BlockCopy(packed, 0, cipher, 0, cipherLen);
            Buffer.BlockCopy(packed, cipherLen, tag, 0, 16);
            byte[] plain = new byte[cipherLen];
            byte[] key = DeriveKey(password, salt, iterations);
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, cipher, tag, plain, Aad(version));
            }
            catch (CryptographicException)
            {
                throw new ArgumentException("口令不正确或备份文件已损坏");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
            string payload = Encoding.UTF8.GetString(plain);
            CryptographicOperations.ZeroMemory(plain);
            return payload;
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt, int iterations)
        => Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, iterations,
            HashAlgorithmName.SHA256, 32);

    private static string GetStr(JsonElement root, string name)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var el)
            && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? "" : "";
}
