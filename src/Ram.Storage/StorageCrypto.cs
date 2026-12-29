using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ram.Storage;

internal static class StorageCrypto
{
    internal const int KeySize = 32;
    internal const int NonceSize = 12;
    internal const int TagSize = 16;
    internal const int SaltSize = 16;
    internal const int Pbkdf2Iterations = 600_000;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    internal static readonly JsonSerializerOptions BackupJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    internal static byte[] DeriveKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, KeySize);

    internal static byte[] Encrypt(byte[] plaintext, string associatedData, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(associatedData));
            var result = new byte[1 + NonceSize + TagSize + ciphertext.Length];
            result[0] = 1;
            Buffer.BlockCopy(nonce, 0, result, 1, NonceSize);
            Buffer.BlockCopy(tag, 0, result, 1 + NonceSize, TagSize);
            Buffer.BlockCopy(ciphertext, 0, result, 1 + NonceSize + TagSize, ciphertext.Length);
            return result;
        }
        finally
        {
            Zero(nonce);
            Zero(ciphertext);
            Zero(tag);
        }
    }

    internal static byte[] Decrypt(byte[] blob, string associatedData, byte[] key)
    {
        if (blob.Length < 1 + NonceSize + TagSize || blob[0] != 1)
            throw new CryptographicException();
        var nonce = blob.AsSpan(1, NonceSize).ToArray();
        var tag = blob.AsSpan(1 + NonceSize, TagSize).ToArray();
        var ciphertext = blob.AsSpan(1 + NonceSize + TagSize).ToArray();
        try
        {
            var plaintext = new byte[ciphertext.Length];
            using (var aes = new AesGcm(key, TagSize))
                aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(associatedData));
            return plaintext;
        }
        finally
        {
            Zero(nonce);
            Zero(tag);
            Zero(ciphertext);
        }
    }

    internal static byte[] EncryptJson<T>(T value, string associatedData, byte[] key)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));
        try
        {
            return Encrypt(bytes, associatedData, key);
        }
        finally
        {
            Zero(bytes);
        }
    }

    internal static T? DecryptJson<T>(byte[] blob, string associatedData, byte[] key) where T : class
    {
        var json = DecryptText(blob, associatedData, key);
        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    internal static string DecryptText(byte[] blob, string associatedData, byte[] key)
    {
        var bytes = Decrypt(blob, associatedData, key);
        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            Zero(bytes);
        }
    }

    internal static void Zero(byte[]? value)
    {
        if (value is not null) CryptographicOperations.ZeroMemory(value);
    }
}
