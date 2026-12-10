using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using HenuSeatTurbo.Core;
using HenuSeatTurbo.Platform;
using HenuSeatTurbo.Server;

var startup = Stopwatch.StartNew();
if (!AppArguments.TryParse(args, out var options))
{
    WindowsIntegration.PrepareConsole();
    Console.Error.WriteLine("参数有误，请检查数据目录和端口。");
    return 1;
}

if (options.CryptoCheck || options.SmokeCheck || options.Bench || options.NoBrowser) WindowsIntegration.PrepareConsole();
try
{
    if (options.CryptoCheck) return await CryptoCheckAsync();
    if (options.SmokeCheck) return await SmokeCheckAsync(options, startup);
    if (options.Bench) return await BenchmarkAsync(options.DataDirectory);

    var name = OperatingSystem.IsWindows() ? @"Local\HenuSeatTurbo_v2" : "HenuSeatTurbo_v2";
    using var instance = new Mutex(true, name, out var createdNew);
    if (!createdNew)
    {
        await WakeInstanceAsync(options);
        return 0;
    }

    // A mutex must be released on the thread that acquired it.
    try { return RunDesktopAsync(options, startup).GetAwaiter().GetResult(); }
    finally { instance.ReleaseMutex(); }
}
catch (Exception error)
{
    var message = AppController.ErrorText(error);
    if (!options.CryptoCheck && !options.SmokeCheck && !options.Bench && !options.NoBrowser && WindowsIntegration.HasDesktop)
        WindowsIntegration.ShowStartupError(message);
    else Console.Error.WriteLine(message);
    return 1;
}

static async Task<int> BenchmarkAsync(string dataDirectory)
{
    using var stop = new CancellationTokenSource();
    void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        stop.Cancel();
    }

    Console.CancelKeyPress += Cancel;
    try
    {
        await BenchmarkRunner.RunAsync(dataDirectory, stop.Token);
        return 0;
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested)
    {
        Console.Error.WriteLine("基准测试已取消。");
        return 130;
    }
    catch (InvalidOperationException error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
    finally { Console.CancelKeyPress -= Cancel; }
}

static async Task<int> RunDesktopAsync(AppArguments options, Stopwatch startup)
{
    using var stop = new CancellationTokenSource();
    var desktop = !options.NoBrowser && WindowsIntegration.HasDesktop;
    await using var app = await AppController.CreateAsync(options.DataDirectory, options.Demo, desktop);
    string? url = null;
    var focusLock = new object();
    void Focus()
    {
        if (!desktop || url is null) return;
        lock (focusLock) WindowsIntegration.OpenAppWindow(url, app.EdgeDirectory);
    }

    await using var server = new LocalUiServer(app, options.Port, Focus, desktop, startup);
    url = server.Url;
    var path = InstancePath(options.DataDirectory);
    var endpoint = new InstanceEndpoint(server.Port, Environment.ProcessId, options.Demo);
    await SecureStore.WriteJsonAsync(path, endpoint);
    using var sharedEndpoint = ShareEndpoint(endpoint);
    using var tray = desktop ? WindowsIntegration.StartTray(app, Focus, stop.Cancel) : null;

    void Cancel(object? sender, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        stop.Cancel();
    }

    Console.CancelKeyPress += Cancel;
    try
    {
        if (options.NoBrowser) Console.WriteLine($"座位助手已启动，端口 {server.Port}。");
        else if (desktop) Focus();
        await Task.Delay(Timeout.InfiniteTimeSpan, stop.Token);
    }
    catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    finally
    {
        Console.CancelKeyPress -= Cancel;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    return 0;
}

static string InstancePath(string root) => Path.Combine(root, "data", "instance.json");

static MemoryMappedFile? ShareEndpoint(InstanceEndpoint endpoint)
{
    if (!OperatingSystem.IsWindows()) return null;
    try
    {
        var mapping = MemoryMappedFile.CreateOrOpen(InstanceEndpoint.MappingName, 12);
        using var view = mapping.CreateViewAccessor();
        view.Write(4, endpoint.ProcessId);
        view.Write(8, endpoint.Demo ? 1 : 0);
        view.Write(0, endpoint.Port);
        return mapping;
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
}

static InstanceEndpoint? ReadSharedEndpoint()
{
    if (!OperatingSystem.IsWindows()) return null;
    try
    {
        using var mapping = MemoryMappedFile.OpenExisting(InstanceEndpoint.MappingName, MemoryMappedFileRights.Read);
        using var view = mapping.CreateViewAccessor(0, 12, MemoryMappedFileAccess.Read);
        return new(view.ReadInt32(0), view.ReadInt32(4), view.ReadInt32(8) == 1);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
}

static async Task WakeInstanceAsync(AppArguments options)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromMilliseconds(700) };
    while (!deadline.IsCancellationRequested)
    {
        try
        {
            var endpoint = ReadSharedEndpoint();
            var fromFile = await SecureStore.ReadJsonAsync<InstanceEndpoint>(InstancePath(options.DataDirectory), deadline.Token);
            if (fromFile is not null && (endpoint is null || endpoint.ProcessId == fromFile.ProcessId)) endpoint = fromFile;
            if (endpoint is { Port: > 0 and <= 65535 } && (!options.Demo || endpoint.Demo))
            {
                using var process = Process.GetProcessById(endpoint.ProcessId);
                if (!process.HasExited)
                {
                    using var response = await http.PostAsync($"http://127.0.0.1:{endpoint.Port}/api/focus",
                        null, deadline.Token);
                    if (response.IsSuccessStatusCode) return;
                }
            }
        }
        catch (Exception error) when (error is IOException or HttpRequestException or JsonException or
            ArgumentException or InvalidOperationException or OperationCanceledException) { }
        try { await Task.Delay(100, deadline.Token); }
        catch (OperationCanceledException) { break; }
    }
}

static async Task<int> SmokeCheckAsync(AppArguments options, Stopwatch startup)
{
    var scratch = Path.Combine(options.DataDirectory, "smoke-" + Guid.NewGuid().ToString("N"));
    try
    {
        await using var app = await AppController.CreateAsync(scratch, demo: true);
        await using var server = new LocalUiServer(app, options.Port, startup: startup);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
            { BaseAddress = new Uri(server.Url), Timeout = TimeSpan.FromSeconds(8) };
        var page = await http.GetStringAsync("/");
        var health = await http.GetFromJsonAsync<JsonElement>("/api/health");
        var state = await http.GetFromJsonAsync<JsonElement>("/api/state");
        var speed = await http.GetFromJsonAsync<JsonElement>("/api/speed-check");
        if (!page.Contains("河大座位助手", StringComparison.Ordinal) || health.GetProperty("mode").GetString() != "demo"
            || !state.GetProperty("needsOnboarding").GetBoolean() || !speed.GetProperty("local").GetProperty("ok").GetBoolean())
            throw new HenuException(ErrorKind.VerificationFailed);
        Console.WriteLine($"本机自检通过。端口 {server.Port}，启动 {server.StartupMs:F1} 毫秒。");
        return 0;
    }
    finally
    {
        // Only this invocation's uniquely named directory is removed.
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
}

static async Task<int> CryptoCheckAsync()
{
    try
    {
        using var input = JsonDocument.Parse(await Console.In.ReadToEndAsync());
        var root = input.RootElement;
        var encrypted = Get(root, "mode") switch
        {
            "v4" => HenuCrypto.EncryptV4Payload(Get(root, "jsonPlaintext") ?? root.GetProperty("payload").GetRawText(),
                Get(root, "now") is { } now ? DateTimeOffset.Parse(now, CultureInfo.InvariantCulture) : null),
            "cas" => HenuCrypto.EncryptCasPassword(Get(root, "password") ?? throw new FormatException(),
                Get(root, "salt") ?? throw new FormatException(), Get(root, "fixedPrefix64"), Get(root, "fixedIv16")),
            _ => throw new FormatException()
        };
        Console.WriteLine(encrypted);
        return 0;
    }
    catch (Exception error) when (error is JsonException or ArgumentException or FormatException
        or KeyNotFoundException or InvalidOperationException or CryptographicException)
    {
        Console.Error.WriteLine("加密检查失败，请核对输入参数。");
        return 1;
    }
}

static string? Get(JsonElement input, string name) =>
    input.TryGetProperty(name, out var value) ? value.GetString() : null;

internal sealed record InstanceEndpoint(int Port, int ProcessId, bool Demo)
{
    public const string MappingName = @"Local\HenuSeatTurbo_v2.endpoint";
}

internal sealed record AppArguments(bool CryptoCheck, bool SmokeCheck, bool Bench, bool Demo,
    bool NoBrowser, string DataDirectory, int Port)
{
    public static bool TryParse(string[] args, out AppArguments options)
    {
        var crypto = false;
        var smoke = false;
        var bench = false;
        var demo = false;
        var noBrowser = false;
        var directory = Environment.GetEnvironmentVariable("HENU_SEAT_DATA_DIR");
        var port = LocalUiServer.DefaultPort;
        options = null!;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--crypto-check": crypto = true; break;
                case "--smoke-check": smoke = true; break;
                case "--bench": bench = true; break;
                case "--demo": demo = true; break;
                case "--no-browser": noBrowser = true; break;
                case "--data-dir" when i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    directory = args[++i];
                    break;
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None,
                    CultureInfo.InvariantCulture, out var parsed) && parsed is >= 0 and <= 65535:
                    port = parsed;
                    i++;
                    break;
                default: return false;
            }
        }
        if ((crypto ? 1 : 0) + (smoke ? 1 : 0) + (bench ? 1 : 0) > 1) return false;
        try
        {
            directory = Path.GetFullPath(string.IsNullOrWhiteSpace(directory)
                ? (bench ? BenchmarkRunner.WorkDirectory : Path.Combine(AppContext.BaseDirectory, "HenuSeatData")) : directory);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return false; }
        options = new(crypto, smoke, bench, demo, noBrowser, directory, port);
        return true;
    }
}
