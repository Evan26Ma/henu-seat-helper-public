using System.Diagnostics;

namespace HenuSeatTurbo.Core;

public sealed class BookingScheduler : IDisposable
{
    private static readonly TimeSpan WarmupLead = TimeSpan.FromSeconds(45);
    private readonly HenuApiClient _api;
    private readonly Func<CancellationToken, Task<SavedSession>>? _refreshSession;
    private readonly object _configurationLock = new();
    private AppConfig _configuration;
    private CancellationTokenSource _revision = new();
    private long _version;
    private bool _disposed;

    private sealed record WarmContext(DateOnly Day, ReadingArea Area, SpaceMap Map);

    public BookingScheduler(HenuApiClient api, AppConfig configuration,
        Func<CancellationToken, Task<SavedSession>>? refreshSession = null)
    {
        _api = api;
        _configuration = Snapshot(configuration);
        _refreshSession = refreshSession;
    }

    public long ConfigurationVersion
    {
        get { lock (_configurationLock) return _version; }
    }

    public long UpdateConfiguration(AppConfig configuration)
    {
        var snapshot = Snapshot(configuration);
        return ReplaceRevision(snapshot);
    }

    public void Stop() => ReplaceRevision(null);

    public Task<BookingResult> RunNextBookingAsync(CancellationToken cancellationToken = default) =>
        RunBookingAsync(null, cancellationToken);

    public async Task<BookingResult> RunBookingAsync(DateTimeOffset? opensAt,
        CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        var (configuration, revision) = CurrentConfiguration();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revision);
        var token = stop.Token;
        try
        {
            var target = opensAt ?? NextOccurrence(EffectiveOpenAt(configuration.OpenAt), _api.SchoolNow);
            await WaitUntilAsync(target - WarmupLead, token);
            progress?.Invoke("正在检查位置…");
            await EnsureSessionAsync(token);

            WarmContext? warm = null;
            var day = SeatSelector.TargetDate(configuration.DateChoice, target);
            try { warm = await PrepareAsync(configuration, day, target, token); }
            catch (HenuException error) when (error.Kind is ErrorKind.DateNotOpen
                or ErrorKind.TomorrowNotOpen or ErrorKind.AreaUnavailable or ErrorKind.TimingUnavailable)
            {
                // Tomorrow's date, area or timing may be published at the opening time.
            }

            await WaitUntilAsync(target, token);
            var schoolNow = _api.SchoolNow;
            var currentDay = SeatSelector.TargetDate(configuration.DateChoice, schoolNow);
            if (warm?.Day != currentDay) warm = await PrepareAsync(configuration, currentDay, schoolNow, token);
            var timing = SeatSelector.ResolveTiming(warm.Map, warm.Day, schoolNow,
                configuration.PreferredTimeStart, configuration.PreferredTimeEnd);
            var seats = await _api.GetSeatsAsync(warm.Area.Id, timing, token);
            if (warm.Map.Coordinates.Count != 0)
                seats = seats.Select(seat => AddCoordinates(seat, warm.Map)).ToArray();
            var effectivePreference = SeatSelector.EnforceAreaRules(configuration.SeatPreference,
                warm.Area.FullName, warm.Area.FloorName);
            var seat = SeatSelector.Select(seats, effectivePreference);
            token.ThrowIfCancellationRequested();
            if (seat is null) return new(BookingStatus.Failed, ErrorKind.SeatUnavailable);
            if (configuration.DryRun) return new(BookingStatus.Skipped, Seat: seat);

            return await _api.SubmitSeatConfirmAsync(warm.Area.Id, seat, timing, token, progress);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new(BookingStatus.Skipped, ErrorKind.Cancelled);
        }
        catch (HenuException error)
        {
            return new(BookingStatus.Failed, error.Kind);
        }
    }

    public async Task RunDailyCheckoutAsync(Func<BookingResult, CancellationToken, Task> report,
        CancellationToken cancellationToken = default)
    {
        var (configuration, revision) = CurrentConfiguration();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, revision);
        var token = stop.Token;
        if (configuration.CheckoutAt is not { } checkout) return;

        try
        {
            var target = NextOccurrence(checkout, _api.SchoolNow);
            while (true)
            {
                await WaitUntilAsync(target - WarmupLead, token);
                BookingResult result;
                try
                {
                    await EnsureSessionAsync(token);
                    await WaitUntilAsync(target, token);
                    var today = SeatSelector.TargetDate("today", _api.SchoolNow);
                    var reservation = (await _api.GetSubscriptionsAsync(token))
                        .FirstOrDefault(item => item.Day == today && item.Id.Length > 0
                            && (item.State is ReservationState.Away or ReservationState.InUse)
                            && (configuration.AreaId.Length == 0 || item.AreaId == configuration.AreaId));
                    result = configuration.DryRun || reservation is null
                        ? new(BookingStatus.Skipped, Reservation: reservation)
                        : await _api.CheckoutAsync(reservation.Id, token);
                }
                catch (HenuException error) { result = new(BookingStatus.Failed, error.Kind); }
                await report(result, token);
                target = target.AddDays(1);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task EnsureSessionAsync(CancellationToken token)
    {
        try { await _api.PrewarmConnectionAsync(token); }
        catch (HenuException error) when (_refreshSession is not null
            && (error.Kind is ErrorKind.Authentication or ErrorKind.DeviceConflict))
        {
            var session = await _refreshSession(token);
            token.ThrowIfCancellationRequested();
            _api.SetSession(session);
            await _api.PrewarmConnectionAsync(token);
        }
    }

    private async Task<WarmContext> PrepareAsync(AppConfig config, DateOnly day, DateTimeOffset reference, CancellationToken token)
    {
        var index = await _api.GetSpaceIndexAsync(token);
        SeatSelector.ResolveDate(config.DateChoice, index.Dates, reference);
        var campuses = config.CampusIds.Length > 0 ? config.CampusIds : index.Campuses.Select(item => item.Id).ToArray();
        var areas = await _api.PickAreasAsync(campuses, day, config.PreferredTimeStart, config.PreferredTimeEnd, token);
        var area = areas.FirstOrDefault(item => config.AreaId.Length > 0 ? item.Id == config.AreaId
            : config.AreaName.Length > 0 && (item.FullName == config.AreaName || item.Name == config.AreaName
                || $"{item.CampusName} / {item.FloorName} / {item.Name}" == config.AreaName))
            ?? throw new HenuException(ErrorKind.AreaUnavailable);
        var map = await _api.GetSpaceMapAsync(area.Id, token);
        SeatSelector.ResolveTiming(map, day, reference, config.PreferredTimeStart, config.PreferredTimeEnd);
        return new(day, area, map);
    }

    private async Task WaitUntilAsync(DateTimeOffset target, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var initial = _api.SchoolNow;
        var offset = _api.ServerClockOffset;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = target - (initial + clock.Elapsed + (_api.ServerClockOffset - offset));
            if (remaining <= TimeSpan.Zero) return;
            if (remaining > TimeSpan.FromMilliseconds(12))
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(remaining.TotalMilliseconds - 8, 1000)), token);
            else
                Thread.SpinWait(64);
        }
    }

    private static TimeOnly EffectiveOpenAt(TimeOnly openAt) =>
        openAt < AppConfig.EarliestOpenAt ? AppConfig.EarliestOpenAt : openAt;

    private static DateTimeOffset NextOccurrence(TimeOnly time, DateTimeOffset now)
    {
        var local = now.ToOffset(HenuCrypto.BeijingOffset);
        var target = new DateTimeOffset(local.Date + time.ToTimeSpan(), local.Offset);
        return target >= local ? target : target.AddDays(1);
    }

    private static Seat AddCoordinates(Seat seat, SpaceMap map) =>
        (!seat.X.HasValue || !seat.Y.HasValue) && map.Coordinates.TryGetValue(seat.Id, out var location)
            ? seat with { X = location.X, Y = location.Y } : seat;

    private static AppConfig Snapshot(AppConfig config) => config with
    {
        CampusIds = config.CampusIds.ToArray(),
        SeatPreference = config.SeatPreference with
        {
            SeatIds = config.SeatPreference.SeatIds.ToArray(),
            SeatNumbers = config.SeatPreference.SeatNumbers.ToArray(),
            BannedSeatNos = config.SeatPreference.BannedSeatNos.ToArray(),
            Tiers = config.SeatPreference.Tiers.Select(tier => tier.ToArray()).ToArray()
        }
    };

    private (AppConfig, CancellationToken) CurrentConfiguration()
    {
        lock (_configurationLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return (_configuration, _revision.Token);
        }
    }

    private long ReplaceRevision(AppConfig? config)
    {
        CancellationTokenSource previous;
        long version;
        lock (_configurationLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            previous = _revision;
            _revision = new();
            if (config is not null) _configuration = config;
            version = ++_version;
        }
        previous.Cancel();
        previous.Dispose();
        return version;
    }

    public void Dispose()
    {
        lock (_configurationLock)
        {
            if (_disposed) return;
            _disposed = true;
            _revision.Cancel();
            _revision.Dispose();
        }
    }
}
