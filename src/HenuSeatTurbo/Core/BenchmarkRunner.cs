using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using HenuSeatTurbo.Server;

namespace HenuSeatTurbo.Core;

public sealed record BenchmarkSample(double MeanMicroseconds, double MedianMicroseconds);

public sealed record BenchmarkLocalMetrics(double DpapiMedianMicroseconds, BenchmarkSample V4,
    BenchmarkSample Cas, double NearbyMedianMicroseconds, double BookingMedianMilliseconds,
    double HealthMilliseconds, bool MockUsesHttpListener);

public static class BenchmarkRunner
{
    public static string WorkDirectory => Path.Combine(
        Environment.GetEnvironmentVariable("HENU_SEAT_TEST_DATA_DIR") is { Length: > 0 } dir ? dir : Path.GetTempPath(),
        "henu-bench");
    private const string SamplePassword = "benchmark-only-password";
    private const string SamplePayload = """{"seat_id":"mock-09","segment":"demo-day"}""";
    private const int CpuSamples = 1000;
    private const int BookingSamples = 20;

    public static async Task RunAsync(string dataDirectory, CancellationToken token)
    {
        var local = await MeasureLocalMetricsAsync(dataDirectory, token);
        Console.WriteLine("河大座位助手 · 本机速度基准");
        Console.WriteLine("全部使用合成样本与回环地址，无需学校账号。");
        Console.WriteLine();
        Console.WriteLine($"进程内 Win32 DPAPI（100 次）  中位数 {local.DpapiMedianMicroseconds:F2} µs");
        Console.WriteLine($"/v4 AES-128-CBC 往返（{CpuSamples} 次）  均值 {local.V4.MeanMicroseconds:F2} µs，中位数 {local.V4.MedianMicroseconds:F2} µs");
        Console.WriteLine($"CAS 密码加密（{CpuSamples} 次）  均值 {local.Cas.MeanMicroseconds:F2} µs，中位数 {local.Cas.MedianMicroseconds:F2} µs");
        Console.WriteLine($"500 座位最近邻（{CpuSamples} 次）  中位数 {local.NearbyMedianMicroseconds:F2} µs");
        Console.WriteLine($"本地预约及核验（{BookingSamples} 次）  中位数 {local.BookingMedianMilliseconds:F3} ms"
            + (local.MockUsesHttpListener ? "（HttpListener）" : "（HttpListener 注册失败，使用回环 TCP HTTP）"));
        Console.WriteLine($"服务冷启动至 /api/health 200  {local.HealthMilliseconds:F3} ms");
        Console.WriteLine("冷启动从创建演示控制器计时，包含本地服务绑定和首个 HTTP 响应。");
        Console.WriteLine();

        const int browserFast = 12_000;
        const int browserSlow = 25_000;
        Console.WriteLine("旧版 Playwright（任务提供的参考区间，本次未复测）");
        Console.WriteLine("  启动浏览器、加载 SPA、点击预约约 12,000–25,000 ms");
        Console.WriteLine($"  相对本次本地预约及核验的用时比约 {browserFast / local.BookingMedianMilliseconds:F1}–{browserSlow / local.BookingMedianMilliseconds:F1}x");
        Console.WriteLine("  首次准备 Node 和 Playwright Chromium 约 180,000–600,000 ms，单独列示。");
        Console.WriteLine();

        var legacy = await MeasurePowerShellMedianAsync(token);
        Console.WriteLine($"旧版 PowerShell DPAPI（3 次进程启动及往返）  中位数 {legacy:F3} ms");
        Console.WriteLine($"凭据加解密实测提速 {legacy * 1000 / local.DpapiMedianMicroseconds:F1}x（两组均包含加密与解密）");
        Console.WriteLine();
        Console.WriteLine("以上反映本机服务启动、凭据加解密与本地协议处理开销。");
        Console.WriteLine($"本次本地预约中位数{(local.BookingMedianMilliseconds < 10 ? "低于" : "达到或超过")} 10 ms。");
        Console.WriteLine("实际预约仍取决于学校服务器和校园网／公网往返延迟，参考约 0.5–3 秒。");
    }

    public static async Task<BenchmarkLocalMetrics> MeasureLocalMetricsAsync(string dataDirectory,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var scratch = Path.Combine(Path.GetFullPath(dataDirectory), "bench-" + Guid.NewGuid().ToString("N"));
        try
        {
            var started = Stopwatch.GetTimestamp();
            await using var app = await AppController.CreateAsync(scratch, demo: true);
            double health;
            await using (var ui = new LocalUiServer(app, preferredPort: 0))
            using (var http = new HttpClient(NewLoopbackHandler()) { Timeout = TimeSpan.FromSeconds(8) })
            using (var response = await http.GetAsync(new Uri(new Uri(ui.Url), "/api/health"), token))
            {
                health = ElapsedMicroseconds(started) / 1000;
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidOperationException($"本机 /api/health 返回 HTTP {(int)response.StatusCode}。");
            }

            var dpapi = Sample(100, () =>
            {
                if (SecureStore.UnprotectHex(SecureStore.ProtectHex(SamplePassword)) != SamplePassword)
                    throw new InvalidOperationException("本机 DPAPI 往返校验失败。");
            }, token);
            var now = DateTimeOffset.UtcNow;
            var v4 = Sample(CpuSamples, () =>
            {
                var encrypted = HenuCrypto.EncryptV4Payload(SamplePayload, now);
                if (HenuCrypto.DecryptV4Payload(encrypted, now) != SamplePayload)
                    throw new InvalidOperationException("/v4 加密往返校验失败。");
            }, token);
            var cas = Sample(CpuSamples, () => HenuCrypto.EncryptCasPassword(SamplePassword, "0123456789abcdef"), token);
            var seats = Enumerable.Range(0, 500).Select(i =>
            {
                var number = i.ToString(CultureInfo.InvariantCulture);
                return new Seat(number, number, i != 0, i % 25, i / 25);
            }).ToArray();
            var nearby = new SeatPreference { Mode = "nearby", SeatIds = ["0"] };
            var selection = Sample(CpuSamples, () =>
            {
                if (SeatSelector.Select(seats, nearby)?.Id != "1")
                    throw new InvalidOperationException("500 座位最近邻校验失败。");
            }, token);

            var (booking, usesHttpListener) = await MeasureBookingAsync(app, token);
            return new(dpapi.MedianMicroseconds, v4, cas, selection.MedianMicroseconds,
                booking, health, usesHttpListener);
        }
        finally
        {
            // Remove only the directory created by this invocation.
            if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        }
    }

    private static SocketsHttpHandler NewLoopbackHandler() =>
        new() { UseProxy = false, AllowAutoRedirect = false, UseCookies = false };

    private static async Task<(double MedianMilliseconds, bool UsesHttpListener)> MeasureBookingAsync(
        AppController app, CancellationToken token)
    {
        var school = new DemoSchool();
        using var mock = new HttpMessageInvoker(school);
        await using var server = new LocalUiServer(app, mock);
        using var api = new HenuApiClient(new Uri(server.Url), NewLoopbackHandler());
        using var scheduler = new BookingScheduler(api, new AppConfig
        {
            AreaId = "south", DateChoice = "tomorrow",
            SeatPreference = new() { Mode = "nearby", SeatNumbers = ["004"] }
        });

        var samples = new double[BookingSamples];
        for (var i = 0; i < samples.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            // Rotate mock accounts to clear the reservation state and area cache while keeping the HTTP pool.
            api.SetSession(new($"benchmark-{i}", [], null, DateTimeOffset.UtcNow));
            var started = Stopwatch.GetTimestamp();
            var result = await scheduler.RunBookingAsync(api.SchoolNow.AddSeconds(-2), token);
            samples[i] = ElapsedMicroseconds(started);
            token.ThrowIfCancellationRequested();
            if (result.Status != BookingStatus.Success || result.Reservation is null || school.Submissions != i + 1)
                throw new InvalidOperationException($"本地预约第 {i + 1} 次未完成提交和核验（{result.Status}，{result.Error}）。");
        }
        return (Median(samples) / 1000, server.UsesHttpListener);
    }

    private static async Task<double> MeasurePowerShellMedianAsync(CancellationToken token)
    {
        var scratch = Path.Combine(WorkDirectory, "powershell-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var samples = new double[3];
            for (var i = 0; i < samples.Length; i++)
                samples[i] = await MeasurePowerShellAsync(scratch, token);
            return Median(samples) / 1000;
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    private static async Task<double> MeasurePowerShellAsync(string scratch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = scratch
        };
        start.Environment["TEMP"] = scratch;
        start.Environment["TMP"] = scratch;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
        start.ArgumentList.Add($$"""
            $ErrorActionPreference = 'Stop'
            Add-Type -AssemblyName System.Security
            $value = '{{SamplePassword}}'
            $data = [Text.Encoding]::Unicode.GetBytes($value)
            $scope = [System.Security.Cryptography.DataProtectionScope]::CurrentUser
            $protected = [System.Security.Cryptography.ProtectedData]::Protect($data, $null, $scope)
            $hex = [BitConverter]::ToString($protected).Replace('-', '')
            $bytes = [byte[]]::new($hex.Length / 2)
            for ($i = 0; $i -lt $bytes.Length; $i++) {
                $bytes[$i] = [Convert]::ToByte($hex.Substring($i * 2, 2), 16)
            }
            $clear = [System.Security.Cryptography.ProtectedData]::Unprotect($bytes, $null, $scope)
            if ([Text.Encoding]::Unicode.GetString($clear) -cne $value) { exit 1 }
            [Console]::WriteLine('OK')
            """);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var process = new Process { StartInfo = start };
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (!process.Start()) throw new InvalidOperationException("旧版 DPAPI 基线无法启动 Windows PowerShell。");
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException("旧版 DPAPI 基线无法启动 Windows PowerShell。", error);
        }

        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var errors = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, errors);
            var elapsed = ElapsedMicroseconds(started);
            if (process.ExitCode != 0 || (await output).Trim() != "OK")
                throw new InvalidOperationException($"Windows PowerShell DPAPI 往返校验失败（退出码 {process.ExitCode}）。");
            return elapsed;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Windows PowerShell DPAPI 基线超过 20 秒。");
        }
    }

    private static BenchmarkSample Sample(int count, Action operation, CancellationToken token)
    {
        for (var i = 0; i < 20; i++)
        {
            token.ThrowIfCancellationRequested();
            operation();
        }

        var samples = new double[count];
        for (var i = 0; i < samples.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var started = Stopwatch.GetTimestamp();
            operation();
            samples[i] = ElapsedMicroseconds(started);
        }
        return new(samples.Average(), Median(samples));
    }

    private static double ElapsedMicroseconds(long started) =>
        (Stopwatch.GetTimestamp() - started) * (1_000_000.0 / Stopwatch.Frequency);

    private static double Median(double[] samples)
    {
        Array.Sort(samples);
        var middle = samples.Length / 2;
        return samples.Length % 2 == 0 ? (samples[middle - 1] + samples[middle]) / 2 : samples[middle];
    }
}
