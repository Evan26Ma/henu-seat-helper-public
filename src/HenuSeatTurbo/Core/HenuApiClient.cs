using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HenuSeatTurbo.Core;

public sealed partial class HenuApiClient : IDisposable
{
    internal static readonly Uri SchoolOrigin = new("https://zwyy.henu.edu.cn");
    internal const string MobileUserAgent = "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1";
    private readonly HttpClient _http;
    private readonly Uri _origin;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;
    private readonly SemaphoreSlim _writeGate = new(1);
    private readonly object _cacheLock = new();
    private SavedSession? _session;
    private AreaCache? _areas;
    private long _offsetTicks;
    private string _bookingAccountScope = "";
    private readonly HashSet<(string Account, DateOnly Day)> _uncertainDates = [];
    private sealed record AreaCache(string Key, SavedSession? Session, long Timestamp, IReadOnlyList<ReadingArea> Areas);

    public HenuApiClient(Uri? origin = null, HttpMessageHandler? handler = null,
        TimeSpan? timeout = null, TimeProvider? clock = null)
    {
        _origin = origin ?? SchoolOrigin;
        _clock = clock ?? TimeProvider.System;
        _timeout = timeout ?? TimeSpan.FromSeconds(8);
        _http = new HttpClient(handler ?? CreateDirectHttpHandler(configurePool: true))
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
    }

    internal static SocketsHttpHandler CreateDirectHttpHandler(bool configurePool = false)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectCallback = static (context, token) =>
                ConnectWithIpv4PreferenceAsync(context.DnsEndPoint, token)
        };
        if (configurePool)
        {
            handler.KeepAlivePingDelay = TimeSpan.FromSeconds(90);
            handler.PooledConnectionIdleTimeout = TimeSpan.FromSeconds(90);
            handler.PooledConnectionLifetime = TimeSpan.FromMinutes(10);
        }
        return handler;
    }

    internal static async ValueTask<System.IO.Stream> ConnectWithIpv4PreferenceAsync(
        DnsEndPoint endPoint, CancellationToken token)
    {
        if (IPAddress.TryParse(endPoint.Host, out var address))
            return await ConnectAddressesAsync([address], endPoint.Port, token).ConfigureAwait(false);

        var addresses = await Dns.GetHostAddressesAsync(endPoint.Host, token).ConfigureAwait(false);
        var ipv4 = Array.FindAll(addresses,
            static address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
        var ipv6 = Array.FindAll(addresses,
            static address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6);
        if (ipv4.Length == 0)
            return await ConnectAddressesAsync(ipv6, endPoint.Port, token).ConfigureAwait(false);
        if (ipv6.Length == 0)
            return await ConnectAddressesAsync(ipv4, endPoint.Port, token).ConfigureAwait(false);

        using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
        var preferred = ConnectAddressesAsync(ipv4, endPoint.Port, race.Token);
        Task<System.Net.Sockets.NetworkStream>? fallback = null;
        System.Net.Sockets.NetworkStream? winner = null;
        try
        {
            var delay = Task.Delay(TimeSpan.FromMilliseconds(250), race.Token);
            await Task.WhenAny(preferred, delay).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (preferred.IsCompletedSuccessfully)
            {
                winner = await preferred.ConfigureAwait(false);
                return winner;
            }

            fallback = ConnectAddressesAsync(ipv6, endPoint.Port, race.Token);
            var first = await Task.WhenAny(preferred, fallback).ConfigureAwait(false);
            System.Net.Sockets.NetworkStream connected;
            try
            {
                connected = await first.ConfigureAwait(false);
            }
            catch (System.Net.Sockets.SocketException)
            {
                var remaining = first == preferred ? fallback : preferred;
                connected = await remaining.ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            winner = connected;
            return winner;
        }
        finally
        {
            race.Cancel();
            await DisposeUnusedConnectionAsync(preferred, winner).ConfigureAwait(false);
            if (fallback is not null)
                await DisposeUnusedConnectionAsync(fallback, winner).ConfigureAwait(false);
        }
    }

    private static async Task<System.Net.Sockets.NetworkStream> ConnectAddressesAsync(
        IPAddress[] addresses, int port, CancellationToken token)
    {
        System.Net.Sockets.SocketException? lastError = null;
        foreach (var address in addresses)
        {
            token.ThrowIfCancellationRequested();
            var socket = new System.Net.Sockets.Socket(address.AddressFamily,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            try
            {
                socket.NoDelay = true;
                await socket.ConnectAsync(address, port, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch (System.Net.Sockets.SocketException error)
            {
                socket.Dispose();
                lastError = error;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        token.ThrowIfCancellationRequested();
        throw lastError ?? new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
    }

    private static async Task DisposeUnusedConnectionAsync(
        Task<System.Net.Sockets.NetworkStream> attempt, System.Net.Sockets.NetworkStream? winner)
    {
        System.Net.Sockets.NetworkStream stream;
        try
        {
            stream = await attempt.ConfigureAwait(false);
        }
        catch
        {
            // Observe failures from attempts that were abandoned or already handled.
            return;
        }

        if (!ReferenceEquals(stream, winner)) stream.Dispose();
    }

    public TimeSpan ServerClockOffset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));
    public DateTimeOffset SchoolNow => _clock.GetUtcNow() + ServerClockOffset;

    public void SetSession(SavedSession? session)
    {
        lock (_cacheLock)
        {
            Volatile.Write(ref _session, session);
            _areas = null;
        }
    }

    internal void SetBookingAccountScope(string? accountId) => Volatile.Write(ref _bookingAccountScope, accountId ?? "");

    public async Task PrewarmConnectionAsync(CancellationToken cancellationToken = default) =>
        _ = await GetSubscriptionsAsync(cancellationToken);

    public async Task<IReadOnlyList<Reservation>> GetSubscriptionsAsync(CancellationToken cancellationToken = default) =>
        await GetSubscriptionsCoreAsync(Volatile.Read(ref _session), cancellationToken);

    public async Task<SpaceIndex> GetSpaceIndexAsync(CancellationToken cancellationToken = default)
    {
        var data = await ReadDataAsync("/v4/space/index", new { }, cancellationToken);
        var dates = RequiredArray(data.Get("date")).Select(item =>
                WireJson.ParseDate(item.ValueKind == JsonValueKind.Object ? item.Text("day", "date") : item.Text()))
            .OfType<DateOnly>().ToArray();
        var campuses = RequiredArray(data.Get("premises"))
            .Select(item => new Campus(item.Text("id"), item.Text("name", "premisesName"))).ToArray();
        return new(dates, campuses);
    }

    public async Task<IReadOnlyList<ReadingArea>> PickAreasAsync(IReadOnlyList<string> campusIds,
        DateOnly day, string startTime = "08:00", string endTime = "23:00", CancellationToken cancellationToken = default)
    {
        var payload = new { premisesIds = campusIds, categoryIds = Array.Empty<string>(), storeyIds = Array.Empty<string>(),
            boutiqueIds = Array.Empty<string>(), date = DateText(day), start_time = startTime, end_time = endTime };
        var key = JsonSerializer.Serialize(payload);
        SavedSession? session;
        lock (_cacheLock)
        {
            session = _session;
            if (_areas is { } cache && cache.Key == key && ReferenceEquals(session, cache.Session)
                && _clock.GetElapsedTime(cache.Timestamp) < TimeSpan.FromSeconds(5))
                return cache.Areas;
        }

        var data = await SendAsync("/v4/space/pick", key, false, session, cancellationToken);
        var areas = Array.AsReadOnly(RequiredArray(data.Get("area"))
            .Select(item => new ReadingArea(item.Text("id"), item.Text("name"), item.Text("nameMerge"),
                item.Text("premisesName"), item.Text("storeyName"), item.Integer("total_num"), item.Integer("free_num")))
            .ToArray());
        lock (_cacheLock)
        {
            if (ReferenceEquals(session, _session)) _areas = new(key, session, _clock.GetTimestamp(), areas);
        }
        return areas;
    }

    public async Task<SpaceMap> GetSpaceMapAsync(string areaId, CancellationToken cancellationToken = default)
    {
        var data = await ReadDataAsync("/v4/Space/map", new { id = areaId }, cancellationToken);
        var dates = data.Get("date");
        var rows = new List<ReservationDay>();
        foreach (var item in RequiredArray(dates.Get("list")))
        {
            if (WireJson.ParseDate(item.Text("day", "date")) is not { } day) continue;
            rows.Add(new(day, item.Text("start_time"), item.Text("end_time"), item.Get("times").Items()
                .Select(segment => new TimeSegment(segment.Text("id"),
                    WireJson.TimeText(segment.Text("start_time", "startTime", "beginTime", "start")),
                    WireJson.TimeText(segment.Text("end_time", "endTime", "end")))).ToArray()));
        }

        var coordinates = new Dictionary<string, Seat>(StringComparer.Ordinal);
        foreach (var name in new[] { "list", "seats", "seat", "space" })
        foreach (var item in data.Get(name).Items())
        {
            var seat = ParseSeat(item);
            if (seat.Id.Length > 0 && seat.X.HasValue && seat.Y.HasValue) coordinates[seat.Id] = seat;
        }
        return new(dates.Integer("reserveType"), rows, coordinates);
    }

    public async Task<IReadOnlyList<Seat>> GetSeatsAsync(string areaId, ReservationTiming timing,
        CancellationToken cancellationToken = default)
    {
        var data = await ReadDataAsync("/v4/Space/seat", new
        {
            id = areaId, day = timing.DayText, label_id = Array.Empty<string>(),
            start_time = timing.StartTime.Length > 0 ? timing.StartTime
                : timing.SegmentStart.Length > 0 ? timing.SegmentStart : "08:00",
            end_time = timing.EndTime.Length > 0 ? timing.EndTime
                : timing.SegmentEnd.Length > 0 ? timing.SegmentEnd : "23:00",
            begdate = "", enddate = ""
        }, cancellationToken);
        return RequiredArray(data.Get("list")).Select(ParseSeat).Where(seat => seat.Id.Length > 0).ToArray();
    }

    public async Task<BookingResult> SubmitSeatConfirmAsync(string areaId, Seat seat, ReservationTiming timing,
        CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            var session = Volatile.Read(ref _session);
            IReadOnlyList<Reservation> before;
            try { before = await GetSubscriptionsCoreAsync(session, cancellationToken); }
            catch (HenuException error) { return new(BookingStatus.Failed, error.Kind, seat); }

            var matching = before.FirstOrDefault(item => Matches(item, areaId, seat, timing));
            if (matching is not null) return new(BookingStatus.AlreadyReserved, Seat: seat, Reservation: matching);
            if (before.Any(item => item.Day == timing.Day))
                return new(BookingStatus.Failed, ErrorKind.ReservationConflict, seat);
            var today = SeatSelector.TargetDate("today", SchoolNow);
            var attempt = (Volatile.Read(ref _bookingAccountScope), timing.Day);
            _uncertainDates.RemoveWhere(item => item.Day < today);
            if (_uncertainDates.Contains(attempt))
                return new(BookingStatus.Unverified, ErrorKind.VerificationFailed, seat);

            var payload = new { seat_id = seat.Id, segment = timing.Segment, day = timing.DayText,
                start_time = timing.StartTime, end_time = timing.EndTime };
            cancellationToken.ThrowIfCancellationRequested();
            var submitError = ErrorKind.None;
            try
            {
                progress?.Invoke("正在提交预约…");
                await SendAsync("/v4/space/confirm", JsonSerializer.Serialize(payload), true, session, cancellationToken);
            }
            catch (HenuException error) { submitError = error.Kind; }
            catch (OperationCanceledException) { submitError = ErrorKind.Cancelled; }

            progress?.Invoke("正在核对结果…");
            Reservation? verified = null;
            try
            {
                var after = await GetSubscriptionsCoreAsync(session, CancellationToken.None);
                verified = after.FirstOrDefault(item => Matches(item, areaId, seat, timing));
            }
            catch (HenuException) { }

            if (submitError is ErrorKind.Timeout or ErrorKind.Network or ErrorKind.Cancelled or ErrorKind.InvalidResponse)
            {
                _uncertainDates.Add(attempt);
                return new(BookingStatus.Unverified, submitError, seat, verified);
            }
            if (verified is not null) return new(BookingStatus.Success, Seat: seat, Reservation: verified);
            if (submitError != ErrorKind.None) return new(BookingStatus.Failed, submitError, seat);

            _uncertainDates.Add(attempt);
            return new(BookingStatus.Unverified, ErrorKind.VerificationFailed, seat);
        }
        finally { _writeGate.Release(); }
    }

    public Task<BookingResult> LeaveAsync(string id, CancellationToken cancellationToken = default) =>
        ChangeReservationAsync("leave", id, cancellationToken);
    public Task<BookingResult> SigninAsync(string id, CancellationToken cancellationToken = default) =>
        ChangeReservationAsync("signin", id, cancellationToken);
    public Task<BookingResult> CheckoutAsync(string id, CancellationToken cancellationToken = default) =>
        ChangeReservationAsync("checkout", id, cancellationToken);
    public Task<BookingResult> CancelAsync(string id, CancellationToken cancellationToken = default) =>
        ChangeReservationAsync("cancel", id, cancellationToken);

    private async Task<BookingResult> ChangeReservationAsync(string action, string id, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await SendAsync("/v4/space/" + action, JsonSerializer.Serialize(new { id }),
                write: !string.Equals(action, "cancel", StringComparison.Ordinal),
                Volatile.Read(ref _session), cancellationToken);
            return new(BookingStatus.Success);
        }
        catch (HenuException error)
        {
            return new(error.Kind is ErrorKind.Timeout or ErrorKind.Network or ErrorKind.InvalidResponse
                ? BookingStatus.Unverified : BookingStatus.Failed, error.Kind);
        }
        catch (OperationCanceledException)
        {
            return new(BookingStatus.Unverified, ErrorKind.Cancelled);
        }
        finally { _writeGate.Release(); }
    }

    private async Task<IReadOnlyList<Reservation>> GetSubscriptionsCoreAsync(SavedSession? session, CancellationToken token)
    {
        var data = await SendAsync("/v4/index/subscribe", "{}", false, session, token);
        return RequiredArray(data).Select(ParseReservation).ToArray();
    }

    private Task<JsonElement> ReadDataAsync(string path, object payload, CancellationToken cancellationToken) =>
        SendAsync(path, JsonSerializer.Serialize(payload), false, Volatile.Read(ref _session), cancellationToken);

    private async Task<JsonElement> SendAsync(string path, string plaintext, bool write, SavedSession? session,
        CancellationToken cancellationToken)
    {
        var target = new Uri(_origin, path);
        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Version = _http.DefaultRequestVersion,
            VersionPolicy = _http.DefaultVersionPolicy,
            Content = new StringContent(write
                ? JsonSerializer.Serialize(new { aesjson = HenuCrypto.EncryptV4Payload(plaintext, SchoolNow) })
                : plaintext, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Origin", _origin.GetLeftPart(UriPartial.Authority));
        request.Headers.Referrer = new Uri(_origin, "/h5/");
        request.Headers.TryAddWithoutValidation("User-Agent", MobileUserAgent);
        if (session is not null)
        {
            request.Headers.TryAddWithoutValidation("authorization", "bearer" + session.Token);
            var cookies = SessionCookies.Header(session.Cookies, target, _clock.GetUtcNow());
            if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        try
        {
            var sent = _clock.GetUtcNow();
            var timestamp = _clock.GetTimestamp();
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.Headers.Date is { } serverTime)
            {
                var midpoint = sent + _clock.GetElapsedTime(timestamp) / 2;
                Interlocked.Exchange(ref _offsetTicks, (serverTime - midpoint).Ticks);
            }
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                || (int)response.StatusCode is >= 300 and < 400)
                throw new HenuException(ErrorKind.Authentication);
            if (!response.IsSuccessStatusCode) throw new HenuException(ErrorKind.Network);

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
            var root = json.RootElement;
            var code = root.Text("code");
            if (code != "0") throw new HenuException(Classify(code, root.Text("msg", "message", "info")));
            var data = root.Get("data");
            return data.ValueKind == JsonValueKind.Undefined ? default : data.Clone();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HenuException(ErrorKind.Timeout);
        }
        catch (HttpRequestException) { throw new HenuException(ErrorKind.Network); }
        catch (IOException) { throw new HenuException(ErrorKind.Network); }
        catch (JsonException) { throw new HenuException(ErrorKind.InvalidResponse); }
    }

    private static ErrorKind Classify(string code, string message)
    {
        if (code == "10001" || message.Contains("其他设备登录") || message.Contains("another device", StringComparison.OrdinalIgnoreCase))
            return ErrorKind.DeviceConflict;
        if (code == "401" || message.Contains("请登录") || message.Contains("重新登录") || message.Contains("登录失效"))
            return ErrorKind.Authentication;
        if (message.Contains("已被") || message.Contains("座位不可") || message.Contains("座位已") || message.Contains("已占用"))
            return ErrorKind.SeatUnavailable;
        return code.Length == 0 ? ErrorKind.InvalidResponse : ErrorKind.Rejected;
    }

    private static bool Matches(Reservation item, string areaId, Seat seat, ReservationTiming timing)
    {
        if (item.Day != timing.Day || item.AreaId != areaId || item.SeatNumber != seat.Number
            || (item.SeatId.Length > 0 && item.SeatId != seat.Id))
            return false;

        if (timing.Segment.Length > 0 && item.Segment.Length > 0)
            return item.Segment == timing.Segment
                && (timing.SegmentStart.Length == 0 || item.StartTime == timing.SegmentStart)
                && (timing.SegmentEnd.Length == 0 || MatchesEndTime(item.EndTime, timing.SegmentEnd));
        var start = timing.Segment.Length > 0 ? timing.SegmentStart : timing.StartTime;
        var end = timing.Segment.Length > 0 ? timing.SegmentEnd : timing.EndTime;
        return start.Length > 0 && end.Length > 0 && item.StartTime == start && MatchesEndTime(item.EndTime, end);
    }

    private static bool MatchesEndTime(string actualEnd, string expectedEnd)
    {
        if (actualEnd == expectedEnd)
            return true;

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        const System.Globalization.DateTimeStyles styles = System.Globalization.DateTimeStyles.None;
        return TimeOnly.TryParseExact(actualEnd, "HH:mm", culture, styles, out var actual)
            && TimeOnly.TryParseExact(expectedEnd, "HH:mm", culture, styles, out var expected)
            && actual == expected.AddMinutes(-1);
    }

    private static Seat ParseSeat(JsonElement item)
    {
        var label = item.Get("in_label");
        return new(item.Text("id", "seat_id", "space_id"), item.Text("no", "spaceName"),
            item.Text("status") == "1" && (label.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined || label.Text() == "1"),
            item.Coordinate("x", "point_x"), item.Coordinate("y", "point_y"), item.Text("status_name"));
    }

    private static Reservation ParseReservation(JsonElement item)
    {
        var state = item.Text("flag_leave") == "1" ? ReservationState.Away
            : item.Text("flag_out") == "1" ? ReservationState.InUse : ReservationState.Reserved;
        var tips = item.Text("seat_tips_zh");
        var backBy = state == ReservationState.Away ? ReturnDeadline().Match(tips).Groups[1].Value : "";
        var begins = item.Text("beginTime");
        return new(item.Text("id"), item.Text("area_id"), item.Text("nameMerge", "areaName"),
            item.Text("space_id", "seat_id"), item.Text("no", "spaceName"),
            WireJson.ParseDate(begins) ?? WireJson.ParseDate(item.Text("day", "date")), WireJson.TimeText(begins),
            WireJson.TimeText(item.Text("endTime")), item.Text("segment", "segment_id"), state, backBy,
            tips, item.Text("type"), item.Text("status"), item.Text("statusname"),
            item.Text("flag_in") == "1", item.Text("oksign") == "1");
    }

    private static JsonElement.ArrayEnumerator RequiredArray(JsonElement value) =>
        value.ValueKind == JsonValueKind.Array ? value.EnumerateArray() : throw new HenuException(ErrorKind.InvalidResponse);

    private static string DateText(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"(?:请\s*)?(\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}(?::\d{2})?)\s*(?:之前|前)\s*(?:签到|回座)")]
    private static partial Regex ReturnDeadline();

    public void Dispose()
    {
        _http.Dispose();
        _writeGate.Dispose();
    }
}

internal static class SessionCookies
{
    public static string Header(IEnumerable<SavedCookie> cookies, Uri target, DateTimeOffset now)
    {
        var selected = cookies.Where(cookie => Applies(cookie, target, now))
            .OrderByDescending(cookie => cookie.Path.Length);
        return string.Join("; ", selected.Select(cookie => cookie.Name + "=" + cookie.Value));
    }

    private static bool Applies(SavedCookie cookie, Uri target, DateTimeOffset now)
    {
        if (cookie.Expires <= now || (cookie.Secure && target.Scheme != "https")
            || cookie.Name.Length == 0 || cookie.Name.Any(c => char.IsControl(c) || c is ';' or '=' or ' ')
            || cookie.Value.Any(c => char.IsControl(c) || c == ';'))
            return false;

        var domain = cookie.Domain.TrimStart('.');
        var sameHost = target.Host.Equals(domain, StringComparison.OrdinalIgnoreCase);
        var parent = cookie.Domain.StartsWith('.') && target.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
        var schoolDomain = domain.Equals("henu.edu.cn", StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith(".henu.edu.cn", StringComparison.OrdinalIgnoreCase);
        return (sameHost || parent) && (schoolDomain || target.IsLoopback)
            && (target.AbsolutePath == cookie.Path
                || target.AbsolutePath.StartsWith(cookie.Path.TrimEnd('/') + "/", StringComparison.Ordinal));
    }
}
