using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace HenuSeatTurbo.Core;

internal sealed class DemoSchool : HttpMessageHandler
{
    private static readonly (string Id, string Name, string Campus)[] Rooms =
    [
        ("south", "三层南自修区", "主馆校区"),
        ("north", "四层北自修区", "主馆校区"),
        ("east", "二层东阅览室", "分馆校区"),
        ("corridor-2f", "二楼走廊自习区", "主馆校区"),
        ("corridor-3f", "三楼走廊自习区", "分馆校区")
    ];
    private readonly object _sync = new();
    private readonly Dictionary<string, List<DemoReservation>> _accounts = new();
    private int _submissions;
    public int Submissions => Volatile.Read(ref _submissions);

    private sealed record DemoReservation(string Id, string Room, int Number, DateOnly Day,
        ReservationState State, DateTimeOffset? BackBy = null);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        // Requests are handled entirely in memory. No network transport is created.
        if (request.RequestUri?.Host != "demo.invalid" ||
            !request.Headers.TryGetValues("authorization", out var values))
            return new(HttpStatusCode.Unauthorized);

        var account = values.Single();
        var raw = await request.Content!.ReadAsStringAsync(token);
        using var outer = JsonDocument.Parse(raw);
        var now = DateTimeOffset.UtcNow;
        var today = SeatSelector.TargetDate("today", now);
        var encrypted = outer.RootElement.Text("aesjson");
        using var decoded = encrypted.Length == 0 ? null : JsonDocument.Parse(
            HenuCrypto.DecryptV4Payload(encrypted, now));
        var input = decoded?.RootElement ?? outer.RootElement;
        var path = request.RequestUri.AbsolutePath.ToLowerInvariant();
        lock (_sync)
        {
            if (!_accounts.TryGetValue(account, out var reservations))
                _accounts[account] = reservations = [];
            reservations.RemoveAll(item => item.Day < today);
            var room = input.Text("id");
            switch (path)
            {
                case "/v4/index/subscribe":
                    return Reply(reservations.Select(item => new
                    {
                        id = item.Id, area_id = item.Room,
                        nameMerge = Rooms.Single(candidate => candidate.Id == item.Room).Name,
                        space_id = item.Room + "-" + item.Number,
                        no = item.Number.ToString("000", CultureInfo.InvariantCulture),
                        beginTime = FormattableString.Invariant($"{item.Day:yyyy-MM-dd} 08:00"),
                        endTime = FormattableString.Invariant($"{item.Day:yyyy-MM-dd} 23:00"), segment = "demo-day",
                        flag_out = item.State == ReservationState.InUse ? 1 : 0,
                        flag_leave = item.State == ReservationState.Away ? 1 : 0,
                        oksign = item.Day == today ? 1 : 0,
                        seat_tips_zh = item.BackBy is { } back ? FormattableString.Invariant($"请在 {back:yyyy-MM-dd HH:mm:ss} 前回座") : ""
                    }).ToArray());
                case "/v4/space/index":
                    return Reply(new { date = new[] { today, today.AddDays(1) },
                        premises = new[] { new { id = "main", name = "主馆校区" }, new { id = "branch", name = "分馆校区" } } });
                case "/v4/space/pick":
                    var pickDay = WireJson.ParseDate(input.Text("date")) ?? today;
                    return Reply(new { area = Rooms.Select(item => new
                    {
                        id = item.Id, name = item.Name, nameMerge = item.Name, premisesName = item.Campus,
                        storeyName = "", total_num = 32,
                        free_num = 24 - reservations.Count(r => r.Room == item.Id && r.Day == pickDay)
                    }).ToArray() });
                case "/v4/space/map":
                    return Reply(new { date = new { reserveType = 1,
                        list = new[] { today, today.AddDays(1) }.Select(day => new
                        {
                            day, start_time = "08:00", end_time = "23:00",
                            times = new[] { new { id = "demo-day", start_time = "08:00", end_time = "23:00" } }
                        }).ToArray() } });
                case "/v4/space/seat":
                    if (!Rooms.Any(item => item.Id == room)) return Reject();
                    var seatDay = WireJson.ParseDate(input.Text("day"));
                    return Reply(new { list = Enumerable.Range(1, 32).Select(number => new
                    {
                        id = room + "-" + number, no = number.ToString("000", CultureInfo.InvariantCulture),
                        status = number % 4 == 0 || reservations.Any(item => item.Room == room
                            && item.Day == seatDay && item.Number == number) ? 0 : 1,
                        x = (number - 1) % 8, y = (number - 1) / 8
                    }).ToArray() });
                case "/v4/space/confirm":
                    Interlocked.Increment(ref _submissions);
                    var seatId = input.Text("seat_id");
                    var separator = seatId.LastIndexOf('-');
                    if (separator <= 0) return Reject();
                    var selectedRoom = seatId[..separator];
                    if (!Rooms.Any(item => item.Id == selectedRoom)
                        || !int.TryParse(seatId.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture,
                            out var selectedNumber) || selectedNumber is < 1 or > 32 || selectedNumber % 4 == 0
                        || WireJson.ParseDate(input.Text("day")) is not { } target) return Reject();
                    reservations.Add(new(Guid.NewGuid().ToString("N"), selectedRoom, selectedNumber, target,
                        target == today ? ReservationState.InUse : ReservationState.Reserved));
                    return Reply(new { });
                case "/v4/space/leave":
                case "/v4/space/signin":
                case "/v4/space/checkout":
                case "/v4/space/cancel":
                    var index = reservations.FindIndex(item => item.Id == room);
                    if (index < 0) return Reject();
                    if (path.EndsWith("/leave", StringComparison.Ordinal))
                        reservations[index] = reservations[index] with { State = ReservationState.Away,
                            BackBy = now.ToOffset(HenuCrypto.BeijingOffset).AddMinutes(30) };
                    else if (path.EndsWith("/signin", StringComparison.Ordinal))
                        reservations[index] = reservations[index] with { State = ReservationState.InUse, BackBy = null };
                    else reservations.RemoveAt(index);
                    return Reply(new { });
                default:
                    return Reject();
            }
        }
    }

    private static HttpResponseMessage Reply(object data) => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(new { code = 0, data }) };

    private static HttpResponseMessage Reject() => new(HttpStatusCode.OK)
        { Content = JsonContent.Create(new { code = 1 }) };
}
