using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace HenuSeatTurbo.Core;

public sealed record ImportedAccounts(string? DefaultProfileId, IReadOnlyList<AccountProfile> Profiles);

public static partial class SecureStore
{
    private const uint UiForbidden = 1;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string ProtectHex(string secret)
    {
        var bytes = Encoding.Unicode.GetBytes(secret);
        try { return Convert.ToHexString(Transform(bytes, protect: true)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static string UnprotectHex(string ciphertext)
    {
        var bytes = Transform(Convert.FromHexString(ciphertext.Trim()), protect: false);
        try { return Encoding.Unicode.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken = default)
    {
        path = Path.GetFullPath(path);
        var gate = PathLocks.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.Asynchronous))
                {
                    await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
                    await stream.FlushAsync(cancellationToken);
                    stream.Flush(flushToDisk: true);
                }

                for (var attempt = 1; ; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        File.Move(temporary, path, overwrite: true);
                        break;
                    }
                    catch (Exception exception) when (attempt < 4 && OperatingSystem.IsWindows() &&
                        exception is (UnauthorizedAccessException or IOException))
                    {
                        await Task.Delay(15 * attempt, cancellationToken);
                    }
                }
            }
            finally
            {
                File.Delete(temporary);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public static async Task<T?> ReadJsonAsync<T>(string path, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
        }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
    }

    public static Task SaveSessionAsync(string path, SavedSession session, CancellationToken cancellationToken = default) =>
        WriteJsonAsync(path, ProtectHex(JsonSerializer.Serialize(session, JsonOptions)), cancellationToken);

    public static async Task<SavedSession?> LoadSessionAsync(string path, CancellationToken cancellationToken = default)
    {
        var encrypted = await ReadJsonAsync<string>(path, cancellationToken);
        return encrypted is null ? null : JsonSerializer.Deserialize<SavedSession>(UnprotectHex(encrypted), JsonOptions);
    }

    public static async Task<ImportedAccounts> ImportLegacyCredentialsAsync(string path,
        CancellationToken cancellationToken = default)
    {
        var json = await ReadJsonAsync<JsonElement>(path, cancellationToken);
        var presets = json.Get("presets");
        var entries = presets.ValueKind == JsonValueKind.Array ? presets.Items() : new[] { json };
        var profiles = entries
            .Where(item => item.Text("username").Length > 0 && item.Text("passwordDpapi").Length > 0)
            .Select(item => new AccountProfile(item.Text("id") is { Length: > 0 } id ? id : "legacy",
                item.Text("name"), item.Text("username"), item.Text("passwordDpapi")))
            .ToArray();
        var preferred = json.Text("defaultPresetId");
        return new(profiles.FirstOrDefault(item => item.Id == preferred)?.Id ?? profiles.FirstOrDefault()?.Id, profiles);
    }

    public static async Task<AppConfig> ImportLegacyConfigAsync(string path, CancellationToken cancellationToken = default)
    {
        var json = await ReadJsonAsync<JsonElement>(path, cancellationToken);
        var defaults = new AppConfig();
        var any = json.Text("grabAnySeat") == "1";
        var strategy = json.Text("seatSelectionMode");
        return defaults with
        {
            DateChoice = ValueOr(json.Text("dateChoice", "date"), defaults.DateChoice),
            AreaId = json.Text("spaceId"),
            AreaName = json.Text("reservationPlace"),
            PreferredTimeStart = ValueOr(json.Text("preferredTimeStart"), defaults.PreferredTimeStart),
            PreferredTimeEnd = ValueOr(json.Text("preferredTimeEnd"), defaults.PreferredTimeEnd),
            OpenAt = TimeOnly.TryParse(json.Text("openAt"), CultureInfo.InvariantCulture, out var time)
                && time >= AppConfig.EarliestOpenAt ? time : AppConfig.EarliestOpenAt,
            DryRun = json.Text("dryRun") == "1",
            SeatPreference = new()
            {
                Mode = any ? "any" : ValueOr(strategy, "exact"),
                SeatIds = Strings(json.Get("candidateSeatIds")),
                SeatNumbers = Strings(json.Get("candidateSeatNos")),
                BannedSeatNos = Strings(json.Get("bannedSeatNos")),
                Tiers = json.Get("tiers").Items().Select(Strings).ToArray()
            }
        };
    }

    public static string SanitizeDiagnosticText(string input)
    {
        var sanitized = SensitiveField().Replace(input, "$1[已脱敏]");
        sanitized = BearerValue().Replace(sanitized, "[已脱敏]");
        sanitized = LongNumber().Replace(sanitized, "[已脱敏]");
        return Ciphertext().Replace(sanitized, "[已脱敏]");
    }

    private static string[] Strings(JsonElement json) => json.Items().Select(value => value.Text()).ToArray();
    private static string ValueOr(string value, string fallback) => value.Length > 0 ? value : fallback;

    private static unsafe byte[] Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("安全凭据存储需要 Windows。");

        var memory = LocalAlloc(0, (nuint)Math.Max(1, data.Length));
        if (memory == 0) throw new CryptographicException("无法为安全凭据分配内存。");

        var input = new DataBlob { Size = data.Length, Data = memory };
        DataBlob output = default;
        try
        {
            data.AsSpan().CopyTo(new Span<byte>((void*)input.Data, input.Size));
            var success = protect
                ? CryptProtectData(in input, null, 0, 0, 0, UiForbidden, out output)
                : CryptUnprotectData(in input, 0, 0, 0, 0, UiForbidden, out output);
            if (!success) throw new CryptographicException("Windows 无法处理当前用户的安全凭据。");
            return new ReadOnlySpan<byte>((void*)output.Data, output.Size).ToArray();
        }
        finally
        {
            FreeBlob(output);
            FreeBlob(input);
        }
    }

    private static unsafe void FreeBlob(DataBlob blob)
    {
        if (blob.Data == 0) return;
        CryptographicOperations.ZeroMemory(new Span<byte>((void*)blob.Data, blob.Size));
        LocalFree(blob.Data);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Size; public nint Data; }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(in DataBlob input, string? description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(in DataBlob input, nint description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalAlloc(uint flags, nuint bytes);

    [GeneratedRegex("""(?im)(["']?\b(?:authorization|(?:set[-_])?cookies?|[\w-]*token|[\w-]*password[\w-]*|aesjson)\b["']?\s*[:=]\s*)(?:"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|[^\r\n}]+)""")]
    private static partial Regex SensitiveField();

    [GeneratedRegex(@"(?i)\bbearer[\t ]*[a-z0-9._~+/=-]+")]
    private static partial Regex BearerValue();

    [GeneratedRegex(@"\d{8,}")]
    private static partial Regex LongNumber();

    [GeneratedRegex(@"(?<![A-Za-z0-9+/_-])(?:[A-Za-z0-9+/_-]{20,}={1,2}|[A-Za-z0-9+/_-]{22,})(?![A-Za-z0-9+/_-])")]
    private static partial Regex Ciphertext();
}
