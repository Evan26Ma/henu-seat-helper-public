using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Text.Json;
using HenuSeatTurbo.Core;
using HenuSeatTurbo.Server;

internal static class UiServerTests
{
    public static async Task DemoWorkflow()
    {
        using var folder = new TestDataDirectory();
        await using var controller = await AppController.CreateAsync(folder.Path, demo: true);
        var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        try
        {
            var requested = ((IPEndPoint)occupied.LocalEndpoint).Port;
            await using var server = new LocalUiServer(controller, requested);
            Check.True(server.Port > 0 && server.Port != requested);
            using var client = Client(server);
            var html = await client.GetStringAsync("/");
            var markup = html.Split("<script>", 2)[0];
            Check.True(markup.Contains("content=\"only light\"", StringComparison.Ordinal));
            foreach (var term in new[]
            {
                "座位预约助手", "登录校园账号", "挑选你想坐的位置", "开启每天定时预约", "完成设置，进入主页",
                "马上帮我预约", "暂离一下", "退座离开", "更多设置", "体验演示模式", "一键速度体检", "使用教程"
            }) Check.True(markup.Contains(term, StringComparison.Ordinal), $"缺少界面文案 {term}");
            Check.True(markup.Contains("id=\"guide-open\"", StringComparison.Ordinal));
            Check.True(markup.Contains("id=\"guide-modal\"", StringComparison.Ordinal));
            Check.True(markup.Contains("id=\"advanced-tools\"", StringComparison.Ordinal));
            Check.True(markup.Contains("id=\"target-summary\"", StringComparison.Ordinal));
            const string jargon = @"\b(?:Playwright|DOM|SPA|Token|Cookie|DPAPI|AES|HTTP|API|JSON|URL|spaceId|dryRun|headless|storageState|sessionStorage|Localhost)\b";
            var visible = Regex.Replace(markup, """(?is)<style>.*?</style>|<[^>]+>""", " ");
            Check.True(!Regex.IsMatch(visible, jargon, RegexOptions.IgnoreCase));
            foreach (var term in new[] { "添加账号", "切换到这个账号", "多账号", "抢座", "恶意", "河大", "金明", "明伦" })
                Check.True(!markup.Contains(term, StringComparison.Ordinal), $"界面仍包含文案 {term}");
            Check.True(!markup.Contains("id=\"motion-toggle\"", StringComparison.Ordinal));
            foreach (var term in new[] { "07:00", "规范预约秩序", "二楼", "走廊", "自动重新登录" })
                Check.True(markup.Contains(term, StringComparison.Ordinal), $"缺少界面文案 {term}");

            var health = await Get(client, "/api/health");
            Check.True(health.GetProperty("ok").GetBoolean());
            Check.Equal("demo", health.GetProperty("mode").GetString());
            Check.Equal("2.0.0", health.GetProperty("version").GetString());
            Check.Equal(server.Port, health.GetProperty("port").GetInt32());
            Check.True(health.GetProperty("startupMs").GetDouble() >= 0);
            Check.True((await Get(client, "/api/state")).GetProperty("needsOnboarding").GetBoolean());

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var events = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            events.EnsureSuccessStatusCode();
            Check.Equal("text/event-stream", events.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await events.Content.ReadAsStreamAsync(deadline.Token));
            Check.Equal("event: ready", await reader.ReadLineAsync(deadline.Token));
            Check.Equal("data: {}", await reader.ReadLineAsync(deadline.Token));

            const string username = "mock-student-3456";
            const string password = "mock-password";
            Check.True((await Post(client, "/api/auth/login", new { username, password }))
                .GetProperty("ok").GetBoolean());
            var account = await Get(client, "/api/account");
            Check.Equal("•••• 3456", account.GetProperty("account").GetProperty("username").GetString());
            var rawAccount = account.GetRawText();
            Check.True(!rawAccount.Contains(username, StringComparison.Ordinal));
            Check.True(!rawAccount.Contains(password, StringComparison.Ordinal));

            var areas = await Get(client, "/api/areas?dateChoice=today");
            var area = areas.GetProperty("areas")[0];
            var areaId = area.GetProperty("id").GetString();
            Check.True(area.GetProperty("freeSeats").GetInt32() > 0);
            var seats = (await Get(client, $"/api/seats?areaId={areaId}&dateChoice=today")).GetProperty("seats");
            Check.True(seats.GetArrayLength() > 0);
            Check.True(seats.EnumerateArray().Any(seat => !seat.GetProperty("isAvailable").GetBoolean()));
            var chosen = seats.EnumerateArray().First(seat => seat.GetProperty("isAvailable").GetBoolean());
            Check.True(chosen.GetProperty("x").ValueKind == JsonValueKind.Number);
            var config = new AppConfig
            {
                DateChoice = "today", AreaId = areaId!, AreaName = area.GetProperty("name").GetString()!,
                OpenAt = new(7, 30), DryRun = true,
                SeatPreference = new() { SeatIds = [chosen.GetProperty("id").GetString()!] }
            };
            await CheckConfigRejected(client, config with { OpenAt = new(6, 30) }, "07:00");

            var corridorSeats = (await Get(client, "/api/seats?areaId=corridor-2f&dateChoice=today")).GetProperty("seats");
            var corridorSeat = corridorSeats.EnumerateArray().First(seat => seat.GetProperty("isAvailable").GetBoolean());
            var corridor = config with
            {
                AreaId = "corridor-2f", AreaName = "二楼走廊自习区",
                SeatPreference = new() { Mode = "exact", SeatIds = [corridorSeat.GetProperty("id").GetString()!] }
            };
            await CheckConfigRejected(client, corridor with
            {
                SeatPreference = corridor.SeatPreference with { Mode = "nearby" }
            }, "走廊");
            await CheckConfigRejected(client, config with
            {
                AreaId = "corridor-3f", AreaName = "三楼走廊自习区", SeatPreference = new() { Mode = "any" }
            }, "走廊");
            using (var accepted = await client.PostAsJsonAsync("/api/config", new { config = corridor }))
            {
                Check.Equal(HttpStatusCode.OK, accepted.StatusCode);
                var payload = await accepted.Content.ReadFromJsonAsync<JsonElement>();
                Check.True(payload.GetProperty("ok").GetBoolean());
            }

            Check.True((await Post(client, "/api/config", new { config, completeOnboarding = true }))
                .GetProperty("ok").GetBoolean());
            Check.True(!(await Get(client, "/api/state")).GetProperty("needsOnboarding").GetBoolean());

            var practice = await Post(client, "/api/dry-run", new { dateChoice = "today" });
            Check.Equal("Skipped", practice.GetProperty("status").GetString());
            Check.Equal(0, controller.DemoSubmissions);
            Check.True((await Get(client, "/api/state")).GetProperty("reservations").GetArrayLength() == 0);
            Check.True((await Post(client, "/api/book-now", new { dateChoice = "today", dryRun = false }))
                .GetProperty("ok").GetBoolean());
            Check.Equal(1, controller.DemoSubmissions);

            var sawProgress = false;
            while (await reader.ReadLineAsync(deadline.Token) is { } line)
            {
                if (line != "event: progress") continue;
                sawProgress = true;
                break;
            }
            Check.True(sawProgress);
            Check.Equal("InUse", await SeatState(client));
            Check.True((await Post(client, "/api/seat-action", new { action = "away" })).GetProperty("ok").GetBoolean());
            Check.Equal("Away", await SeatState(client));
            Check.True((await Get(client, "/api/state")).GetProperty("currentSeat").GetProperty("backBy").TryGetDateTimeOffset(out _));
            Check.True((await Post(client, "/api/seat-action", new { action = "back" })).GetProperty("ok").GetBoolean());
            Check.Equal("InUse", await SeatState(client));
            Check.True((await Post(client, "/api/seat-action", new { action = "leave" })).GetProperty("ok").GetBoolean());
            Check.True((await Get(client, "/api/state")).GetProperty("currentSeat").ValueKind == JsonValueKind.Null);

            await Post(client, "/api/schedule/toggle", new { enabled = true });
            var scheduled = await Get(client, "/api/state");
            Check.True(scheduled.GetProperty("scheduleEnabled").GetBoolean());
            Check.True(scheduled.GetProperty("nextBookingAt").TryGetDateTimeOffset(out _));
            await Post(client, "/api/schedule/toggle", new { enabled = false });
            Check.True(!(await Get(client, "/api/state")).GetProperty("scheduleEnabled").GetBoolean());

            var speed = await Get(client, "/api/speed-check");
            Check.True(speed.GetProperty("local").GetProperty("ok").GetBoolean());
            Check.True(speed.GetProperty("local").GetProperty("selectionUs").GetDouble() >= 0);
            Check.True(speed.GetProperty("responseMs").GetDouble() >= 0);
            Check.Equal(1, controller.DemoSubmissions);
        }
        finally { occupied.Stop(); }
    }

    public static async Task OriginsAndAccount()
    {
        using var folder = new TestDataDirectory();
        await using var controller = await AppController.CreateAsync(folder.Path, demo: true);
        var focusCount = 0;
        await using var server = new LocalUiServer(controller, 0, () => Interlocked.Increment(ref focusCount));
        using var client = Client(server);
        foreach (var origin in new[] { "https://elsewhere.invalid", $"http://127.0.0.1:{server.Port}.invalid", "null" })
        {
            using var forged = new HttpRequestMessage(HttpMethod.Post, "/api/focus");
            forged.Headers.TryAddWithoutValidation("Origin", origin);
            using var rejected = await client.SendAsync(forged);
            Check.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
            var payload = await rejected.Content.ReadFromJsonAsync<JsonElement>();
            Check.True(payload.GetProperty("message").GetString()!.Contains("拦截", StringComparison.Ordinal));
        }
        Check.Equal(0, Volatile.Read(ref focusCount));
        using var local = new HttpRequestMessage(HttpMethod.Post, "/api/focus");
        local.Headers.TryAddWithoutValidation("Origin", $"http://localhost:{server.Port}");
        using var accepted = await client.SendAsync(local);
        accepted.EnsureSuccessStatusCode();
        Check.Equal(1, Volatile.Read(ref focusCount));

        var captcha = await Post(client, "/api/auth/login", new { username = "need_captcha", password = "example" });
        Check.True(captcha.GetProperty("needsCaptcha").GetBoolean());
        using var picture = await client.GetAsync("/api/auth/captcha");
        picture.EnsureSuccessStatusCode();
        Check.Equal("image/png", picture.Content.Headers.ContentType?.MediaType);
        Check.True((await picture.Content.ReadAsByteArrayAsync()).AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }));
        var slider = await Post(client, "/api/auth/login", new { username = "need_slider", password = "example" });
        Check.True(slider.GetProperty("needsBrowser").GetBoolean());

        var edge = await Post(client, "/api/auth/edge-login", new { username = "2026000001" });
        Check.True(edge.GetProperty("ok").GetBoolean());
        var first = (await Get(client, "/api/account")).GetProperty("account");
        Check.Equal("•••• 0001", first.GetProperty("username").GetString());
        var login = await Post(client, "/api/auth/login", new { username = "2026000002", password = "example" });
        Check.True(login.GetProperty("ok").GetBoolean());
        var account = (await Get(client, "/api/account")).GetProperty("account");
        Check.Equal("•••• 0002", account.GetProperty("username").GetString());
        Check.True((await Get(client, "/api/state")).GetProperty("signedIn").GetBoolean());

        using var removedAccounts = await client.GetAsync("/api/accounts");
        Check.Equal(HttpStatusCode.NotFound, removedAccounts.StatusCode);
        foreach (var route in new[] { "/api/accounts/switch", "/api/accounts/delete" })
        {
            using var removedAction = await client.PostAsJsonAsync(route, new { id = "1" });
            Check.Equal(HttpStatusCode.NotFound, removedAction.StatusCode);
        }

        var logout = await Post(client, "/api/auth/logout", new { });
        Check.True(logout.GetProperty("ok").GetBoolean());
        Check.Equal(JsonValueKind.Null, (await Get(client, "/api/account")).GetProperty("account").ValueKind);
        var signedOut = await Get(client, "/api/state");
        Check.True(!signedOut.GetProperty("signedIn").GetBoolean());
        Check.True(signedOut.GetProperty("needsOnboarding").GetBoolean());
        Check.Equal(0, controller.DemoSubmissions);
    }

    private static HttpClient Client(LocalUiServer server) => new(new SocketsHttpHandler
        { UseProxy = false, AllowAutoRedirect = false })
        { BaseAddress = new Uri(server.Url), Timeout = TimeSpan.FromSeconds(10) };

    private static async Task<string?> SeatState(HttpClient client) =>
        (await Get(client, "/api/state")).GetProperty("currentSeat").GetProperty("state").GetString();

    private static Task<JsonElement> Get(HttpClient client, string path) => client.GetFromJsonAsync<JsonElement>(path);

    private static async Task CheckConfigRejected(HttpClient client, AppConfig config, string expectedMessage)
    {
        using var response = await client.PostAsJsonAsync("/api/config", new { config });
        Check.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Check.True(payload.GetProperty("message").GetString()!.Contains(expectedMessage, StringComparison.Ordinal),
            payload.GetRawText());
    }

    private static async Task<JsonElement> Post(HttpClient client, string path, object body)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var message = await response.Content.ReadFromJsonAsync<JsonElement>();
        Check.True(response.IsSuccessStatusCode, $"{path}：{message.GetRawText()}");
        return message;
    }
}

internal sealed class TestDataDirectory : IDisposable
{
    public string Path { get; }

    public TestDataDirectory()
    {
        var root = Environment.GetEnvironmentVariable("HENU_SEAT_TEST_DATA_DIR");
        if (string.IsNullOrWhiteSpace(root)) root = System.IO.Path.GetTempPath();
        Path = Directory.CreateDirectory(System.IO.Path.Combine(root, "henu-seat-test-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
