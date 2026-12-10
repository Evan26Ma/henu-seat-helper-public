using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HenuSeatTurbo.Core;

public static class HenuCrypto
{
    private const string CasAlphabet = "ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678";
    private static ReadOnlySpan<byte> V4Iv => "ZZWBKJ_ZHIHUAWEI"u8;
    public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    public static string DayKey(DateTimeOffset? now = null)
    {
        var date = (now ?? DateTimeOffset.UtcNow).ToOffset(BeijingOffset)
            .ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        return date + new string(date.Reverse().ToArray());
    }

    public static string EncryptV4Payload(string jsonPlaintext, DateTimeOffset? now = null) =>
        Encrypt(jsonPlaintext, Encoding.UTF8.GetBytes(DayKey(now)), V4Iv);

    public static string DecryptV4Payload(string ciphertext, DateTimeOffset? now = null)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(DayKey(now));
        return Encoding.UTF8.GetString(aes.DecryptCbc(Convert.FromBase64String(ciphertext), V4Iv));
    }

    public static string EncryptCasPassword(string password, string salt,
        string? fixedPrefix64 = null, string? fixedIv16 = null)
    {
        var key = Encoding.UTF8.GetBytes(salt.Trim().Trim('\uFEFF').Trim());
        var prefix = fixedPrefix64 ?? RandomString(64);
        var iv = Encoding.UTF8.GetBytes(fixedIv16 ?? RandomString(16));
        if (key.Length != 16 || iv.Length != 16 || prefix.Length != 64)
            throw new ArgumentException("统一认证的加密参数格式有误。");
        try
        {
            return Encrypt(prefix + password, key, iv);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static string RandomString(int length) => string.Create(length, CasAlphabet, (span, alphabet) =>
    {
        for (var i = 0; i < span.Length; i++)
            span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
    });

    private static string Encrypt(string plaintext, byte[] key, ReadOnlySpan<byte> iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            return Convert.ToBase64String(aes.EncryptCbc(bytes, iv));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
