using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using HenuSeatTurbo.Core;

internal sealed class SchoolMock : IAsyncDisposable
{
    private readonly LocalMock _mock;
    private readonly object _gate = new();
    private string _state = "none";
    private string _action = "";
    public DateOnly Today { get; } = SeatSelector.TargetDate("today", DateTimeOffset.UtcNow);
    public ConcurrentQueue<string> Calls { get; } = new();
    public ConcurrentQueue<(string Path, DateTimeOffset At)> Observed { get; } = new();
    public string ConfirmMode { get; init; } = "success";
    public string Mismatch { get; init; } = "seat";
    public bool EmptyTips { get; set; }
    public bool UseSegmentReservation { get; init; }
    public DateOnly Day => Today.AddDays(1);
    public string DayText => Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public SchoolMock() => _mock = new(RespondAsync);
    public HenuApiClient Connect(TimeSpan? timeout = null) =>
        new(_mock.Origin, new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }, timeout);
    public int Count(string path) => Calls.Count(call => call == path);
    public void SetInitial(string state) { lock (_gate) _state = state; }

    private async Task RespondAsync(HttpListenerContext context, CancellationToken stop)
    {
        var request = context.Request;
        var path = request.Url!.AbsolutePath;
        Calls.Enqueue(path);
        Observed.Enqueue((path, DateTimeOffset.UtcNow));
        Check.Equal("POST", request.HttpMethod);
        var body = await LocalMock.BodyAsync(request);
        using var json = JsonDocument.Parse(body);
        var payload = json.RootElement;
        object result;
        switch (path)
        {
            case "/v4/index/subscribe":
                lock (_gate)
                {
                    result = _state == "none"
                        ? new { code = "0", data = Array.Empty<object>() }
                        : new { code = "0", data = new[] { ReservationData() } };
                }
                break;
            case "/v4/space/index":
                result = new { code = 0, data = new { date = new[] { Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), DayText },
                    premises = new[] { new { id = 1, name = "主馆" } } } };
                break;
            case "/v4/space/pick":
                Check.True(payload.TryGetProperty("premisesIds", out _));
                result = new { code = 0, data = new { area = new[] { new { id = "A", name = "阅览室",
                    nameMerge = "主馆 / 一楼 / 阅览室", premisesName = "主馆", storeyName = "一楼", total_num = 4, free_num = 1 } } } };
                break;
            case "/v4/Space/map":
                Check.Equal("A", payload.GetProperty("id").GetString());
                result = new { code = 0, data = new
                {
                    date = new { reserveType = 3, list = new[] { new { day = DayText, start_time = "08:00", end_time = "23:00" } } },
                    list = new[] { new { id = "S", x = 2, y = 3 } }
                } };
                break;
            case "/v4/Space/seat":
                Check.Equal(DayText, payload.GetProperty("day").GetString());
                Check.Equal("08:00", payload.GetProperty("start_time").GetString());
                result = new { code = 0, data = new { list = new object[] {
                    new { id = "S", no = "09", status = 1, in_label = (int?)null },
                    new { id = "R", no = "10", status = "1", in_label = "0" },
                    new { id = "T", no = "11", status = 0 },
                    new { id = "U", no = "12", status = 0 }
                } } };
                break;
            case ApiTests.Confirm:
                using (var clear = Decrypt(payload))
                {
                    var confirm = clear.RootElement;
                    Check.Equal("S", confirm.GetProperty("seat_id").GetString());
                    Check.Equal(DayText, confirm.GetProperty("day").GetString());
                    Check.Equal("08:00", confirm.GetProperty("start_time").GetString());
                    Check.Equal("23:00", confirm.GetProperty("end_time").GetString());
                }
                if (ConfirmMode == "taken")
                {
                    result = new { code = 2, msg = "座位已被其他读者预约" };
                    break;
                }
                if (ConfirmMode == "timeout")
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stop);
                    return;
                }
                lock (_gate) _state = ConfirmMode == "mismatch" ? "mismatch" : "reserved";
                result = new { code = 0 };
                break;
            case "/v4/space/leave":
            case "/v4/space/signin":
            case "/v4/space/checkout":
            case "/v4/space/cancel":
                if (path == "/v4/space/cancel")
                {
                    Check.True(!payload.TryGetProperty("aesjson", out _));
                    Check.Equal("sub", payload.GetProperty("id").GetString());
                }
                else
                {
                    using var clear = Decrypt(payload);
                    Check.Equal("sub", clear.RootElement.GetProperty("id").GetString());
                }
                lock (_gate)
                {
                    _action = path;
                    _state = _action switch
                    {
                        "/v4/space/leave" => "away",
                        "/v4/space/signin" => "in-use",
                        _ => "none"
                    };
                }
                result = new { code = "0" };
                break;
            default:
                throw new InvalidOperationException($"Mock 收到未定义的路由 {path}");
        }

        await LocalMock.JsonAsync(context.Response, result);
    }

    private object ReservationData()
    {
        var mismatch = _state == "mismatch" ? Mismatch : "";
        var day = _action.Length == 0 && _state == "in-use" ? Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : mismatch == "date" ? Day.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : DayText;
        return new
        {
            id = "sub", no = mismatch == "seat" ? "10" : "09", space_id = "S",
            area_id = mismatch == "area" ? "B" : "A", nameMerge = "阅览室",
            beginTime = day + (mismatch == "time" ? " 10:00:00" : " 08:00:00"),
            endTime = day + (UseSegmentReservation ? " 22:59:59" : " 23:00:00"),
            flag_out = _state == "in-use" ? 1 : 0, flag_leave = _state == "away" ? 1 : 0,
            seat_tips_zh = _state == "away" && !EmptyTips ? $"请 {DayText} 20:21 之前签到" : ""
        };
    }

    private static JsonDocument Decrypt(JsonElement payload) =>
        JsonDocument.Parse(HenuCrypto.DecryptV4Payload(payload.GetProperty("aesjson").GetString()!));

    public ValueTask DisposeAsync() => _mock.DisposeAsync();
}

internal sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply)
    : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        reply(request, cancellationToken);
}

internal static class ApiTests
{
    public const string Confirm = "/v4/space/confirm";
    public const string Subscribe = "/v4/index/subscribe";
    private static readonly Seat Target = new("S", "09", true);
    private static ReservationTiming Timing(SchoolMock school) => new(school.Day, "", "08:00", "23:00");

    public static async Task BookAndVerify()
    {
        await VerifyBooking(useSegment: false);
        await VerifyBooking(useSegment: true);
    }

    private static async Task VerifyBooking(bool useSegment)
    {
        await using var school = new SchoolMock { UseSegmentReservation = useSegment };
        using var client = school.Connect();
        var timing = Timing(school);
        var seats = await client.GetSeatsAsync("A", timing);
        Check.Equal(1, seats.Count(seat => seat.IsAvailable));

        if (useSegment)
            timing = timing with { Segment = "1758671", SegmentStart = "08:00", SegmentEnd = "23:00" };

        var result = await client.SubmitSeatConfirmAsync("A", seats[0], timing);
        Check.Equal(BookingStatus.Success, result.Status);
        Check.Equal(school.Day, result.Reservation?.Day);
        Check.True(school.Calls.TakeLast(3).SequenceEqual([Subscribe, Confirm, Subscribe]));

        if (useSegment)
        {
            Check.Equal("", result.Reservation?.Segment);
            Check.Equal("08:00", result.Reservation?.StartTime);
            Check.Equal("22:59", result.Reservation?.EndTime);
        }
    }

    public static async Task ExistingAndConcurrent()
    {
        await using (var school = new SchoolMock())
        {
            school.SetInitial("reserved");
            using var client = school.Connect();
            var result = await client.SubmitSeatConfirmAsync("A", Target, Timing(school));
            Check.Equal(BookingStatus.AlreadyReserved, result.Status);
            Check.Equal(0, school.Count(Confirm));
            var conflict = await client.SubmitSeatConfirmAsync("B", Target, Timing(school));
            Check.Equal(ErrorKind.ReservationConflict, conflict.Error);
            Check.Equal(0, school.Count(Confirm));
        }
        await using (var school = new SchoolMock())
        {
            using var client = school.Connect();
            var results = await Task.WhenAll(client.SubmitSeatConfirmAsync("A", Target, Timing(school)),
                client.SubmitSeatConfirmAsync("A", Target, Timing(school)));
            Check.Equal(1, results.Count(result => result.Status == BookingStatus.Success));
            Check.Equal(1, results.Count(result => result.Status == BookingStatus.AlreadyReserved));
            Check.Equal(1, school.Count(Confirm));
        }
    }

    public static async Task Taken()
    {
        await using var school = new SchoolMock { ConfirmMode = "taken" };
        using var client = school.Connect();
        var result = await client.SubmitSeatConfirmAsync("A", Target, Timing(school));
        Check.Equal(BookingStatus.Failed, result.Status);
        Check.Equal(ErrorKind.SeatUnavailable, result.Error);
        Check.True(school.Calls.SequenceEqual([Subscribe, Confirm, Subscribe]));
    }

    public static async Task Timeout()
    {
        await using var school = new SchoolMock { ConfirmMode = "timeout" };
        using var client = school.Connect(TimeSpan.FromMilliseconds(800));
        var result = await client.SubmitSeatConfirmAsync("A", Target, Timing(school));
        Check.Equal(BookingStatus.Unverified, result.Status);
        Check.Equal(ErrorKind.Timeout, result.Error);
        Check.True(school.Calls.SequenceEqual([Subscribe, Confirm, Subscribe]));
        var repeated = await client.SubmitSeatConfirmAsync("A", Target, Timing(school));
        Check.Equal(BookingStatus.Unverified, repeated.Status);
        Check.Equal(1, school.Count(Confirm));
    }

    public static async Task Mismatched()
    {
        foreach (var field in new[] { "date", "area", "seat", "time" })
        {
            await using var school = new SchoolMock { ConfirmMode = "mismatch", Mismatch = field };
            using var client = school.Connect();
            var result = await client.SubmitSeatConfirmAsync("A", Target, Timing(school));
            Check.Equal(BookingStatus.Unverified, result.Status);
            Check.Equal(ErrorKind.VerificationFailed, result.Error);
            Check.Equal(1, school.Count(Confirm));
        }
    }

    public static async Task Actions()
    {
        await using var school = new SchoolMock();
        using var client = school.Connect();
        Check.Equal(BookingStatus.Success, (await client.LeaveAsync("sub")).Status);
        var away = (await client.GetSubscriptionsAsync()).Single();
        Check.Equal(ReservationState.Away, away.State);
        Check.Equal($"{school.DayText} 20:21", away.BackBy);
        school.EmptyTips = true;
        Check.Equal("", (await client.GetSubscriptionsAsync()).Single().BackBy);
        Check.Equal(BookingStatus.Success, (await client.SigninAsync("sub")).Status);
        Check.Equal(ReservationState.InUse, (await client.GetSubscriptionsAsync()).Single().State);
        Check.Equal(BookingStatus.Success, (await client.CheckoutAsync("sub")).Status);
        Check.Equal(0, (await client.GetSubscriptionsAsync()).Count);
        Check.Equal(BookingStatus.Success, (await client.CancelAsync("sub")).Status);
        Check.Equal(1, school.Count("/v4/space/cancel"));
    }

    public static async Task DeviceAndClock()
    {
        var offset = TimeSpan.FromSeconds(23);
        using var client = new HenuApiClient(new Uri("http://localhost/"), new Stub((request, _) =>
        {
            Check.Equal("bearermock-token", request.Headers.GetValues("authorization").Single());
            Check.Equal("sid=mock-cookie", request.Headers.GetValues("Cookie").Single());
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"code":10001}""") };
            response.Headers.Date = DateTimeOffset.UtcNow + offset;
            return Task.FromResult(response);
        }));
        client.SetSession(new("mock-token", [
            new("sid", "mock-cookie", "localhost", "/", null),
            new("expired", "x", "localhost", "/", DateTimeOffset.UtcNow.AddSeconds(-1)),
            new("wrong", "x", "invalid.example", "/", null)], null, DateTimeOffset.UtcNow));
        var conflict = await Check.ErrorAsync(ErrorKind.DeviceConflict, () => client.GetSubscriptionsAsync());
        Check.True(conflict.Message.Contains("其他设备"));
        Check.True((client.ServerClockOffset - offset).Duration() < TimeSpan.FromSeconds(1.5));
    }

    public static async Task AreaCache()
    {
        await using var school = new SchoolMock();
        using var client = school.Connect();
        var first = await client.PickAreasAsync(["1"], school.Day);
        Check.Equal("A", first.Single().Id);
        await client.PickAreasAsync(["1"], school.Day);
        Check.Equal(1, school.Count("/v4/space/pick"));
        client.SetSession(new("session", [], null, DateTimeOffset.UtcNow));
        await client.PickAreasAsync(["1"], school.Day);
        Check.Equal(2, school.Count("/v4/space/pick"));
    }
}
