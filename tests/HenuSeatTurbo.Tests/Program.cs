using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HenuSeatTurbo.Core;

Console.OutputEncoding = Encoding.UTF8;
static async Task AuthDebugTargetAndIpv4Loopback()
{
    const System.Reflection.BindingFlags internalStatic =
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
    var select = typeof(HenuSeatTurbo.Core.EdgeCdpLoginFallback).GetMethod("SelectDebugTarget", internalStatic)!;
    using var targets = System.Text.Json.JsonDocument.Parse("""
        [
          {"type":"page","url":"edge://sync-confirmation-dialog/","webSocketDebuggerUrl":"ws://127.0.0.1:9222/devtools/page/dialog"},
          {"type":"page","url":"https://ids.henu.edu.cn/","webSocketDebuggerUrl":"ws://127.0.0.1:9223/devtools/page/wrong-port"},
          {"type":"page","url":"HTTPS://ids.henu.edu.cn/","webSocketDebuggerUrl":"ws://127.0.0.1:9222/devtools/page/cas"}
        ]
        """);
    var target = (Uri?)select.Invoke(null, new object[] { targets.RootElement, 9222 });
    Check.True(target?.AbsoluteUri == "ws://127.0.0.1:9222/devtools/page/cas");

    var connect = typeof(HenuSeatTurbo.Core.HenuApiClient).GetMethod("ConnectWithIpv4PreferenceAsync", internalStatic)!;
    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    try
    {
        using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var endpoint = new System.Net.DnsEndPoint("localhost", port);
        var connection = (ValueTask<System.IO.Stream>)connect.Invoke(null, new object[] { endpoint, deadline.Token })!;
        using var stream = await connection;
        using var accepted = await listener.AcceptTcpClientAsync(deadline.Token);
        await stream.WriteAsync(new byte[] { 42 }, deadline.Token);
        var received = new byte[1];
        await accepted.GetStream().ReadExactlyAsync(received, deadline.Token);
        Check.True(received[0] == 42);
    }
    finally
    {
        listener.Stop();
    }
}

var tests = new (string Name, Func<Task> Test)[]
{
    ("调试页面筛选与 IPv4 回环连接", AuthDebugTargetAndIpv4Loopback),
    ("V4 加解密与北京时间跨天", CoreTests.V4),
    ("CAS 固定前缀和 IV", CoreTests.Cas),
    ("DPAPI 往返和 100 次性能检测", CoreTests.Dpapi),
    ("原子 JSON 与旧版配置和凭据", CoreTests.Store),
    ("诊断日志脱敏", CoreTests.Redaction),
    ("四种选座策略和可用状态", CoreTests.Selection),
    ("开放日期与两种预约时段", CoreTests.Timing),
    ("预约成功并逐字段核验", ApiTests.BookAndVerify),
    ("已有预约与并发不重复提交", ApiTests.ExistingAndConcurrent),
    ("预约未成功仍查询核验", ApiTests.Taken),
    ("提交超时仍核验且总共只提交一次", ApiTests.Timeout),
    ("日期、区域、座位和时段不匹配", ApiTests.Mismatched),
    ("暂离、回座、签离、取消与暂离截止", ApiTests.Actions),
    ("设备冲突与服务器时间校准", ApiTests.DeviceAndClock),
    ("区域缓存与会话变更", ApiTests.AreaCache),
    ("CAS 无验证码直登", AuthTests.WithoutCaptcha),
    ("CAS 图形验证码等待与提交", AuthTests.WithCaptcha),
    ("CAS 密码错误中文显示", AuthTests.WrongPassword),
    ("CAS 滑块转人工登录窗口", AuthTests.BrowserFallback),
    ("CAS /v4/login/cas 重定向与 /v4/login/user 换取令牌", AuthTests.RealCasTokenExchange),
    ("定时预热、选座及试运行零提交", SchedulerTests.DryRun),
    ("定时提交与配置版本、取消、停止", SchedulerTests.RunAndCancel),
    ("每日签离与试运行零写入", SchedulerTests.Checkout),
    ("本机速度基准指标", BenchmarkTests.LocalMetrics),
    ("演示服务回退端口、向导、预约、暂离和实时更新", UiServerTests.DemoWorkflow),
    ("本地来源校验、验证码和单账号管理", UiServerTests.OriginsAndAccount)
};

var stopwatch = Stopwatch.StartNew();
var passed = 0;
foreach (var (name, test) in tests)
{
    try
    {
        await test();
        passed++;
        Console.WriteLine($"通过  {name}");
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"失败  {name}：{error}");
    }
}
Console.WriteLine($"共 {tests.Length} 项，通过 {passed} 项，失败 {tests.Length - passed} 项，用时 {stopwatch.Elapsed.TotalSeconds:F2} 秒。");
return passed == tests.Length ? 0 : 1;

internal static class Check
{
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"预期 [{expected}]，实际 [{actual}]");
    }

    public static void True(bool condition, string message = "条件未满足")
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static void Error(ErrorKind kind, Action action)
    {
        try { action(); }
        catch (HenuException error) { Equal(kind, error.Kind); return; }
        throw new InvalidOperationException($"未收到预期错误 {kind}");
    }

    public static async Task<HenuException> ErrorAsync(ErrorKind kind, Func<Task> action)
    {
        try { await action(); }
        catch (HenuException error) { Equal(kind, error.Kind); return error; }
        throw new InvalidOperationException($"未收到预期错误 {kind}");
    }
}

internal static class CoreTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 10, 19, 16, 0, 0, TimeSpan.Zero);

    public static Task V4()
    {
        const string json = """{"seat_id":"座位-09","segment":""}""";
        Check.Equal("2026101991016202", HenuCrypto.DayKey(Midnight.AddTicks(-1)));
        Check.Equal("2026102002016202", HenuCrypto.DayKey(Midnight.ToOffset(TimeSpan.FromHours(-7))));
        var encrypted = HenuCrypto.EncryptV4Payload(json, Midnight);
        Check.Equal("N85Ywz2ZNP++uyAtXousvvZqaZhH/WXh2cKdssl/O9ExQFOYjoHj1jPQ/LTaMnij", encrypted);
        Check.Equal(json, HenuCrypto.DecryptV4Payload(encrypted, Midnight));
        Check.True(encrypted != HenuCrypto.EncryptV4Payload(json, Midnight.AddTicks(-1)));
        return Task.CompletedTask;
    }

    public static Task Cas()
    {
        Check.Equal("tK6z5f8Sr2GzSYEuFTNVVu6asWFrcpectBityl60j0WcHo2iMFg17xfmAhjKswmd7AZoFvGbJ6KNYsaiRTtqkwTsbLCjG/CTpJhsHgPsKCE=",
            HenuCrypto.EncryptCasPassword("测试Pass!", " 0123456789abcdef ", new string('A', 64), new string('2', 16)));
        return Task.CompletedTask;
    }

    public static Task Dpapi()
    {
        const string secret = "SeatHelperSecure🔐";
        Check.Equal(secret, SecureStore.UnprotectHex(SecureStore.ProtectHex(secret)));
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 100; i++)
            Check.Equal(secret, SecureStore.UnprotectHex(SecureStore.ProtectHex(secret)));
        var average = stopwatch.Elapsed.TotalMilliseconds / 100;
        Console.WriteLine($"      DPAPI 加解密往返均值 {average:F3} 毫秒");
        Check.True(average < 1, "DPAPI 加解密往返均值未达到 1 毫秒");
        return Task.CompletedTask;
    }

    public static async Task Store()
    {
        using var testData = new TestDataDirectory();
        var folder = new DirectoryInfo(testData.Path);
        var config = Path.Combine(folder.FullName, "config.json");
        await File.WriteAllTextAsync(config, """{"dateChoice":"today","spaceId":"A1","candidateSeatNos":[9],"openAt":"07:30:00","grabAnySeat":true,"dryRun":true}""");
        var migrated = await SecureStore.ImportLegacyConfigAsync(config);
        Check.Equal("any", migrated.SeatPreference.Mode);
        Check.Equal("9", migrated.SeatPreference.SeatNumbers.Single());
        Check.Equal(new TimeOnly(7, 30), migrated.OpenAt);
        await File.WriteAllTextAsync(config, """{"openAt":"06:30:00"}""");
        Check.Equal(AppConfig.EarliestOpenAt, (await SecureStore.ImportLegacyConfigAsync(config)).OpenAt);
        var writer = Enumerable.Range(0, 8).Select(i =>
            SecureStore.WriteJsonAsync(config, migrated with { AreaId = i.ToString() }));
        await Task.WhenAll(writer);
        var restored = await SecureStore.ReadJsonAsync<AppConfig>(config);
        Check.True(restored is { DryRun: true, DateChoice: "today" });
        Check.True(int.TryParse(restored!.AreaId, out var id) && id is >= 0 and < 8);
        Check.Equal(0, folder.GetFiles("*.tmp").Length);

        var path = Path.Combine(folder.FullName, "accounts.json");
        var hex = SecureStore.ProtectHex("测试密码").ToLowerInvariant();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
        {
            defaultPresetId = "2",
            presets = new[]
            {
                new { id = "1", username = "mock-one", passwordDpapi = hex },
                new { id = "2", username = "mock-two", passwordDpapi = hex }
            }
        }));
        var imported = await SecureStore.ImportLegacyCredentialsAsync(path);
        Check.Equal("2", imported.DefaultProfileId);
        Check.Equal("测试密码", SecureStore.UnprotectHex(imported.Profiles[1].PasswordDpapi));
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { username = "old", passwordDpapi = hex }));
        Check.Equal("legacy", (await SecureStore.ImportLegacyCredentialsAsync(path)).DefaultProfileId);
        var profile = imported.Profiles[1];
        await SecureStore.WriteJsonAsync(path, profile);
        Check.Equal(profile, await SecureStore.ReadJsonAsync<AccountProfile>(path));

        var sessionPath = Path.Combine(folder.FullName, "session.json");
        var session = new SavedSession("secret-session", [new("sid", "secret-cookie", "localhost", "/", null)],
            """{"foo":"bar"}""", Midnight);
        await SecureStore.SaveSessionAsync(sessionPath, session);
        Check.True(!(await File.ReadAllTextAsync(sessionPath)).Contains(session.Token));
        var sessionRead = (await SecureStore.LoadSessionAsync(sessionPath))!;
        Check.Equal(session.Token, sessionRead.Token);
        Check.Equal(session.Cookies.Single(), sessionRead.Cookies.Single());
        Check.Equal(session.UserInfo, sessionRead.UserInfo);
        Check.Equal(Midnight, sessionRead.CreatedAt);

        var record = new RunRecord(Midnight, BookingStatus.Unverified, ErrorKind.Timeout, "响应超时");
        var recordPath = Path.Combine(folder.FullName, "record.json");
        await SecureStore.WriteJsonAsync(recordPath, record);
        Check.Equal(record, await SecureStore.ReadJsonAsync<RunRecord>(recordPath));

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await SecureStore.WriteJsonAsync(config, new AppConfig(), cancelled.Token); }
        catch (OperationCanceledException) { }
        Check.Equal(0, folder.GetFiles("*.tmp").Length);
        Check.Equal(restored.AreaId, (await SecureStore.ReadJsonAsync<AppConfig>(config))?.AreaId);
    }

    public static Task Redaction()
    {
        var text = SecureStore.SanitizeDiagnosticText("""
            authorization: bearerAuthSecret
            Bearer freeSecret
            {"token":"value-abc","password":"pass abc","cookie":"sid=cookie-secret"}
            Cookie: sid=other-cookie; id=logged
            学号2026102012；短编号A12
            N85Ywz2ZNP++uyAtXousvQ==
            """);
        foreach (var value in new[] { "AuthSecret", "freeSecret", "value-abc", "pass abc", "cookie-secret",
            "other-cookie", "2026102012", "N85Ywz2" })
            Check.True(!text.Contains(value), $"脱敏遗漏 {value}");
        Check.True(text.Contains("短编号A12"));
        return Task.CompletedTask;
    }

    public static Task Selection()
    {
        Seat[] seats = [new("a", "10", false, 0, 0), new("b", "11", true, 6, 6),
            new("c", "16", true, 1, 2), new("d", "12", false, 0, 1)];
        Check.Equal("b", SeatSelector.Select(seats, new() { SeatIds = ["a", "b"] })?.Id);
        Check.Equal<string?>(null, SeatSelector.Select(seats, new() { SeatNumbers = ["12"] })?.Id);
        Check.Equal("c", SeatSelector.Select(seats, new() { Mode = "nearby", SeatNumbers = ["10"] })?.Id);
        var withoutCoordinates = seats.Select(seat => seat with { X = null, Y = null }).ToArray();
        Check.Equal("b", SeatSelector.Select(withoutCoordinates, new() { Mode = "nearby", SeatNumbers = ["10"] })?.Id);
        Check.Equal("c", SeatSelector.Select(seats, new() { Mode = "tiered", Tiers = [["10", "11"], ["16"]],
            BannedSeatNos = ["11"] })?.Id);
        Check.Equal("b", SeatSelector.Select(seats, new() { Mode = "any" })?.Id);

        Check.True(SeatSelector.IsCorridorExactOnlyArea("二楼走廊自习区"));
        Check.True(SeatSelector.IsCorridorExactOnlyArea("三层走廊"));
        Check.True(!SeatSelector.IsCorridorExactOnlyArea("四楼走廊"));
        Check.True(!SeatSelector.IsCorridorExactOnlyArea("三层南自修区"));
        Check.Equal("exact", SeatSelector.EnforceAreaRules(new() { Mode = "nearby" }, "二楼走廊自习区").Mode);
        Check.Equal("exact", SeatSelector.EnforceAreaRules(new() { Mode = "any" }, "3F走廊").Mode);
        Check.Equal("nearby", SeatSelector.EnforceAreaRules(new() { Mode = "nearby" }, "三层南自修区").Mode);
        return Task.CompletedTask;
    }

    public static Task Timing()
    {
        var day = new DateOnly(2026, 10, 20);
        Check.Equal(day, SeatSelector.ResolveDate("today", [day], Midnight));
        Check.Equal(day, SeatSelector.ResolveDate("tomorrow", [day], Midnight.AddTicks(-1)));
        Check.Error(ErrorKind.TomorrowNotOpen, () => SeatSelector.ResolveDate("tomorrow", [day], Midnight));
        var map = new SpaceMap(1, [new(day, "08:00", "23:00", [new("seg", "08:00", "10:00")])],
            new Dictionary<string, Seat>());
        Check.Equal(new ReservationTiming(day, "seg", "", "", "08:00", "10:00"), SeatSelector.ResolveTiming(map, day, Midnight));
        var timing = SeatSelector.ResolveTiming(map with { ReserveType = 3 }, day, Midnight.AddHours(9).AddSeconds(2), "08:30", "20:00");
        Check.Equal(new ReservationTiming(day, "", "09:01", "20:00"), timing);
        Check.Error(ErrorKind.TimingUnavailable, () => SeatSelector.ResolveTiming(map, day.AddDays(1), Midnight));
        return Task.CompletedTask;
    }
}
