using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using HenuSeatTurbo.Platform;

namespace HenuSeatTurbo.Core;

public sealed class AppController : IAsyncDisposable
{
    private sealed record StoredAccount(AccountProfile Profile, string? SessionDpapi);
    private sealed record Settings(AppConfig Config, bool Onboarded, bool Scheduled, StoredAccount? Account = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActiveId = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StoredAccount[]? Accounts = null);
    private sealed record Snapshot(Settings Settings, Reservation[] Reservations, RunRecord[] Records, string? SeatMessage);
    private sealed record LoginAttempt(CancellationTokenSource Stop, Task<SavedSession> Result,
        TaskCompletionSource<byte[]> Image, TaskCompletionSource<string?> Answer, string Username, string Password);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1);
    private readonly SemaphoreSlim _recordGate = new(1);
    private readonly SemaphoreSlim _sessionRefreshGate = new(1);
    private readonly object _stateLock = new();
    private readonly HenuApiClient _api;
    private readonly BookingScheduler _scheduler;
    private readonly DemoSchool? _school;
    private readonly string _settingsPath;
    private readonly string _recordsPath;
    private readonly bool _desktop;
    private readonly Task _poll;
    private Snapshot _view;
    private SavedSession? _session;
    private LoginAttempt? _login;
    private Task _scheduledWork = Task.CompletedTask;
    private CancellationTokenSource? _scheduleStop;

    public bool Demo => _school is not null;
    public int DemoSubmissions => _school?.Submissions ?? 0;
    public string DataDirectory { get; }
    public string EdgeDirectory => Path.Combine(DataDirectory, "edge-app-v2");
    public event Action<string, string>? Changed;
    public event Action<string>? BookingNotice;
    public bool ScheduleEnabled => View.Settings.Scheduled;
    public string? TrayAction => CurrentSeat(View)?.State switch
    {
        ReservationState.Away => "back",
        ReservationState.InUse => "away",
        _ => null
    };

    private Snapshot View => Volatile.Read(ref _view);
    private Settings Current => View.Settings;

    private AppController(string root, bool demo, bool desktop, Settings settings, RunRecord[] records)
    {
        DataDirectory = root;
        _desktop = desktop;
        _settingsPath = SettingsPath(root, demo);
        _recordsPath = RecordsPath(root, demo);
        _view = new(settings, [], records, null);
        _school = demo ? new DemoSchool() : null;
        _api = demo ? new(new Uri("https://demo.invalid"), _school) : new();
        _session = RestoreSession(settings.Account);
        _api.SetBookingAccountScope(settings.Account?.Profile.Id);
        _api.SetSession(_session);
        _scheduler = new(_api, settings.Config, RefreshSessionAsync);
        StartSchedule();
        _poll = PollAsync();
    }

    public static async Task<AppController> CreateAsync(string dataDirectory, bool demo, bool desktop = false)
    {
        var root = Path.GetFullPath(dataDirectory);
        foreach (var name in new[] { "data", "logs", "edge-app-v2" })
            Directory.CreateDirectory(Path.Combine(root, name));
        var settingsFile = SettingsPath(root, demo);
        var protectSettings = OperatingSystem.IsWindows();
        Settings? settings;
        if (protectSettings)
        {
            var encrypted = await SecureStore.ReadJsonAsync<string>(settingsFile);
            settings = encrypted is null ? null : JsonSerializer.Deserialize<Settings>(SecureStore.UnprotectHex(encrypted), Json);
        }
        else settings = await SecureStore.ReadJsonAsync<Settings>(settingsFile);
        settings ??= new(new(), false, false);
        settings = settings with
        {
            Config = NormalizeConfig(settings.Config), Account = ResolveSingleAccount(settings),
            ActiveId = null, Accounts = null
        };
        var records = await SecureStore.ReadJsonAsync<RunRecord[]>(RecordsPath(root, demo)) ?? [];
        return new(root, demo, desktop, settings, records.Take(20).ToArray());
    }

    private static AppConfig NormalizeConfig(AppConfig config) => config with
    {
        OpenAt = config.OpenAt < AppConfig.EarliestOpenAt ? AppConfig.EarliestOpenAt : config.OpenAt,
        SeatPreference = SeatSelector.EnforceAreaRules(config.SeatPreference, config.AreaName)
    };

    private static StoredAccount? ResolveSingleAccount(Settings settings) =>
        settings.Account ?? settings.Accounts?.FirstOrDefault(account => account.Profile.Id == settings.ActiveId)
            ?? settings.Accounts?.FirstOrDefault();

    private static string SettingsPath(string root, bool demo) =>
        Path.Combine(root, "data", demo ? "demo-settings.json" : "settings.json");
    private static string RecordsPath(string root, bool demo) =>
        Path.Combine(root, "logs", demo ? "demo-recent.json" : "recent.json");

    private void UpdateView(Func<Snapshot, Snapshot> update)
    {
        lock (_stateLock) Volatile.Write(ref _view, update(_view));
        Changed?.Invoke("state", "");
    }

    public object State()
    {
        var snapshot = View;
        var config = snapshot.Settings.Config;
        return new
        {
            demo = Demo, needsOnboarding = !snapshot.Settings.Onboarded, signedIn = snapshot.Settings.Account is not null,
            account = AccountView(snapshot.Settings.Account), config, reservations = snapshot.Reservations.Select(SeatView),
            currentSeat = CurrentSeat(snapshot) is { } seat ? SeatView(seat) : null,
            seatMessage = snapshot.SeatMessage, scheduleEnabled = snapshot.Settings.Scheduled,
            nextBookingAt = snapshot.Settings.Scheduled ? Next(config.OpenAt) : (DateTimeOffset?)null,
            autoStart = _desktop && WindowsIntegration.IsAutoStartEnabled(),
            desktop = _desktop, records = snapshot.Records.Select(item => new { item.CreatedAt, message = Clean(item.Message) })
        };
    }

    private Reservation? CurrentSeat(Snapshot snapshot)
    {
        var today = SeatSelector.TargetDate("today", _api.SchoolNow);
        return snapshot.Reservations.FirstOrDefault(item => item.Day == today);
    }

    private static object SeatView(Reservation seat)
    {
        var backBy = DateTime.TryParseExact(seat.BackBy, ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var deadline)
            ? new DateTimeOffset(deadline, HenuCrypto.BeijingOffset) : (DateTimeOffset?)null;
        var backInSeconds = backBy is { } due ? Math.Max(0, (int)Math.Ceiling((due - DateTimeOffset.UtcNow).TotalSeconds)) : (int?)null;
        return new { seat.AreaName, seat.SeatNumber, seat.Day, state = seat.State.ToString(), backBy, backInSeconds };
    }

    public object? Account() => AccountView(Current.Account);

    private static object? AccountView(StoredAccount? account) => account is null ? null : new
    {
        username = Mask(account.Profile.Username), webOnly = account.Profile.Name == "网页登录"
    };

    private static string Mask(string username) => username.Length <= 4 ? "••••" : "•••• " + username[^4..];

    public byte[]? Captcha => Volatile.Read(ref _login)?.Image.Task is { IsCompletedSuccessfully: true } image
        ? image.Result : null;

    public async Task<object> LoginAsync(string username, string password, string captcha, CancellationToken token)
    {
        username = username.Trim();
        if (username.Length is < 1 or > 80 || password.Length is < 1 or > 256 || captcha.Length > 32)
            throw new HenuException(ErrorKind.InvalidConfiguration);
        if (captcha.Length > 0 && _login is { } pending && pending.Username == username && pending.Password == password)
        {
            pending.Answer.TrySetResult(captcha);
            return await FinishLoginAsync(pending, token);
        }

        await CancelLoginAsync();
        var image = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        stop.CancelAfter(TimeSpan.FromMinutes(3));
        async Task<string?> Ask(byte[] bytes, CancellationToken deadline)
        {
            image.TrySetResult(bytes);
            return captcha.Length > 0 ? captcha : await answer.Task.WaitAsync(deadline);
        }

        var task = Demo ? DemoLoginAsync(username, password, Ask, stop.Token)
            : new CasAuthClient().LoginAsync(username, password, Ask, stop.Token);
        var attempt = new LoginAttempt(stop, task, image, answer, username, password);
        Volatile.Write(ref _login, attempt);
        if (captcha.Length == 0)
        {
            await Task.WhenAny(task, image.Task).WaitAsync(token);
            if (!task.IsCompleted && image.Task.IsCompletedSuccessfully)
                return new { ok = false, needsCaptcha = true, message = HumanizeError.Translate(ErrorKind.CaptchaRequired) };
        }
        return await FinishLoginAsync(attempt, token);
    }

    private async Task<object> FinishLoginAsync(LoginAttempt attempt, CancellationToken token)
    {
        try
        {
            var session = await attempt.Result.WaitAsync(token);
            await SaveAccountAsync(attempt.Username, attempt.Password, session, token);
            return new { ok = true, message = "登录成功。" };
        }
        catch (HenuException error) when (error.Kind == ErrorKind.BrowserRequired)
        {
            return new { ok = false, needsBrowser = true, message = "请点下方的网页辅助登录，在弹出的窗口里完成验证。" };
        }
        finally { await CancelLoginAsync(); }
    }

    private async Task CancelLoginAsync()
    {
        var previous = Interlocked.Exchange(ref _login, null);
        if (previous is null) return;
        previous.Stop.Cancel();
        try { await previous.Result; }
        catch (Exception) { /* The request that owns this attempt reports its error. */ }
        previous.Stop.Dispose();
    }

    private static async Task<SavedSession> DemoLoginAsync(string username, string password,
        Func<byte[], CancellationToken, Task<string?>> ask, CancellationToken token)
    {
        if (username == "need_slider" || password == "need_slider")
            throw new HenuException(ErrorKind.BrowserRequired);
        if (username == "need_captcha" || password == "need_captcha")
        {
            var code = RandomNumberGenerator.GetInt32(1000, 10000).ToString(CultureInfo.InvariantCulture);
            if ((await ask(DemoCaptcha.Draw(code), token))?.Trim() != code)
                throw new HenuException(ErrorKind.PasswordRejected);
        }
        return DemoSession(username);
    }

    private static SavedSession DemoSession(string username) => new(
        Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(username))), [], null, DateTimeOffset.UtcNow);

    public async Task<object> EdgeLoginAsync(string username, CancellationToken token)
    {
        await CancelLoginAsync();
        username = username.Trim();
        if (username.Length == 0 && Demo) username = "演示同学";
        if (username.Length > 80) throw new HenuException(ErrorKind.InvalidConfiguration);
        if (!Demo && !_desktop) throw new HenuException(ErrorKind.BrowserMissing);
        var session = Demo ? DemoSession(username) : await new EdgeCdpLoginFallback(EdgeDirectory)
            .LoginAsync(new Uri(HenuApiClient.SchoolOrigin, "/h5/"), token);
        // Match the stored account using the identity returned by the authenticated window.
        var verifiedName = Demo ? username : SchoolUsername(session.UserInfo);
        await SaveAccountAsync(verifiedName ?? "网页登录 " + Guid.NewGuid().ToString("N")[..4], null,
            session, token, webOnly: verifiedName is null);
        return new { ok = true, message = "网页辅助登录成功。" };
    }

    private static string? SchoolUsername(string? userInfo)
    {
        if (string.IsNullOrEmpty(userInfo)) return null;
        try
        {
            using var document = JsonDocument.Parse(userInfo);
            var value = document.RootElement.Text("user_no", "username", "userId", "id").Trim();
            return value.Length is > 0 and <= 80 && !value.Any(char.IsControl) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private async Task SaveAccountAsync(string username, string? password, SavedSession session, CancellationToken token,
        bool webOnly = false)
    {
        var current = Current;
        var existing = current.Account is { } saved && saved.Profile.Username == username ? saved : null;
        var profile = new AccountProfile(existing?.Profile.Id ?? Guid.NewGuid().ToString("N"), webOnly ? "网页登录" : "", username,
            Demo || password is null ? existing?.Profile.PasswordDpapi ?? "" : SecureStore.ProtectHex(password));
        var encrypted = Demo ? null : SecureStore.ProtectHex(JsonSerializer.Serialize(session, Json));
        await SwitchSettingsAsync(current with
        {
            Account = new(profile, encrypted), ActiveId = null, Accounts = null
        }, session, token);
    }

    public async Task<object> SignOutAsync(CancellationToken token)
    {
        await CancelLoginAsync();
        await SwitchSettingsAsync(Current with
        {
            Account = null, ActiveId = null, Accounts = null, Scheduled = false, Onboarded = false
        }, session: null, token: token);
        return new { ok = true, message = "已退出当前账号。" };
    }

    private SavedSession? RestoreSession(StoredAccount? account)
    {
        if (account is null) return null;
        if (Demo) return DemoSession(account.Profile.Username);
        if (account.SessionDpapi is not { } encrypted) return null;
        try { return JsonSerializer.Deserialize<SavedSession>(SecureStore.UnprotectHex(encrypted), Json); }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException
            or PlatformNotSupportedException) { return null; }
    }

    private async Task<SavedSession> RefreshSessionAsync(CancellationToken token)
    {
        var account = Current.Account ?? throw new HenuException(ErrorKind.Authentication);
        if (Demo) return DemoSession(account.Profile.Username);
        if (account.Profile.PasswordDpapi.Length == 0) throw new HenuException(ErrorKind.Authentication);

        var previousSession = Volatile.Read(ref _session);
        await _sessionRefreshGate.WaitAsync(token);
        try
        {
            if (Current.Account?.Profile != account.Profile)
                throw new HenuException(ErrorKind.Authentication);
            if (Volatile.Read(ref _session) is { } refreshed && !ReferenceEquals(refreshed, previousSession))
                return refreshed;

            var password = SecureStore.UnprotectHex(account.Profile.PasswordDpapi);
            var session = await new CasAuthClient().LoginAsync(account.Profile.Username, password, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            var current = Current;
            if (current.Account is not { } stored || stored.Profile != account.Profile)
                throw new HenuException(ErrorKind.Authentication);

            var encrypted = SecureStore.ProtectHex(JsonSerializer.Serialize(session, Json));
            var settings = current with { Account = stored with { SessionDpapi = encrypted } };
            await WriteSettingsAsync(settings, token);
            _api.SetSession(session);
            Volatile.Write(ref _session, session);
            UpdateView(view => view with { Settings = settings });
            return session;
        }
        finally { _sessionRefreshGate.Release(); }
    }

    private async Task EnsureSessionAsync(CancellationToken token)
    {
        if (_session is not null) return;
        _session = await RefreshSessionAsync(token);
        _api.SetSession(_session);
    }

    private async Task<T> WithAutoLoginAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        await EnsureSessionAsync(token);
        try { return await action(token); }
        catch (HenuException error) when (error.Kind is ErrorKind.Authentication or ErrorKind.DeviceConflict
            && Current.Account is { } account && (Demo || account.Profile.PasswordDpapi.Length > 0))
        {
            var session = await RefreshSessionAsync(token);
            _api.SetSession(session);
            return await action(token);
        }
    }

    private async Task SaveSettingsAsync(Settings settings, CancellationToken token)
    {
        await WriteSettingsAsync(settings, token);
        UpdateView(view => view with { Settings = settings });
    }

    private Task WriteSettingsAsync(Settings settings, CancellationToken token) => OperatingSystem.IsWindows()
        ? SecureStore.WriteJsonAsync(_settingsPath, SecureStore.ProtectHex(JsonSerializer.Serialize(settings, Json)), token)
        : SecureStore.WriteJsonAsync(_settingsPath, settings, token);

    private async Task SwitchSettingsAsync(Settings settings, SavedSession? session, CancellationToken token)
    {
        await StopScheduleAsync();
        try
        {
            await WriteSettingsAsync(settings, token);
            _session = session;
            _api.SetBookingAccountScope(settings.Account?.Profile.Id);
            _api.SetSession(session);
            UpdateView(view => view with { Settings = settings, Reservations = [], SeatMessage = null });
            await RefreshSeatsAsync(token);
        }
        finally { StartSchedule(); }
    }

    public async Task<object> ConfigureAsync(AppConfig config, bool complete, bool? scheduleEnabled, CancellationToken token)
    {
        ValidateDate(config.DateChoice);
        if (config.OpenAt < AppConfig.EarliestOpenAt)
            throw new HenuException(ErrorKind.BookingTooEarly);
        var preference = config.SeatPreference;
        if (SeatSelector.IsCorridorExactOnlyArea(config.AreaName) && preference?.Mode is "nearby" or "any")
            throw new HenuException(ErrorKind.CorridorExactOnly);
        if (string.IsNullOrWhiteSpace(config.AreaId) && string.IsNullOrWhiteSpace(config.AreaName)
            || preference is null || preference.Mode is not ("exact" or "nearby" or "tiered" or "any")
            || config.CampusIds is null || preference.SeatIds is null || preference.SeatNumbers is null
            || preference.Tiers is null || preference.Tiers.Any(tier => tier is null)
            || preference.BannedSeatNos is null
            || (preference.Mode is "exact" or "nearby") && preference.SeatIds.Length + preference.SeatNumbers.Length == 0
            || preference.Mode == "tiered" && !preference.Tiers.Any(tier => tier.Length > 0)
            || !TimeOnly.TryParse(config.PreferredTimeStart, out var start)
            || !TimeOnly.TryParse(config.PreferredTimeEnd, out var end) || start >= end)
            throw new HenuException(ErrorKind.InvalidConfiguration);
        if (complete && Current.Account is null) throw new HenuException(ErrorKind.Authentication);
        await StopScheduleAsync();
        try
        {
            await SaveSettingsAsync(Current with { Config = config, Onboarded = complete || Current.Onboarded,
                Scheduled = scheduleEnabled ?? Current.Scheduled }, token);
        }
        finally { StartSchedule(); }
        return new { ok = true, message = "设置已保存。" };
    }

    public async Task<object> ToggleAsync(bool enabled, CancellationToken token)
    {
        if (enabled && (Current.Account is null || !Current.Onboarded))
            throw new HenuException(ErrorKind.InvalidConfiguration);
        await StopScheduleAsync();
        try { await SaveSettingsAsync(Current with { Scheduled = enabled }, token); }
        finally { StartSchedule(); }
        return new { ok = true, message = enabled ? "每天定时预约已开启。" : "每天定时预约已暂停。" };
    }

    public async Task<object> AreasAsync(string choice, CancellationToken token)
    {
        ValidateDate(choice);
        return await WithAutoLoginAsync<object>(async ct =>
        {
            var index = await _api.GetSpaceIndexAsync(ct);
            var day = SeatSelector.ResolveDate(choice, index.Dates, _api.SchoolNow);
            var config = Current.Config;
            var areas = await _api.PickAreasAsync(index.Campuses.Select(item => item.Id).ToArray(), day,
                config.PreferredTimeStart, config.PreferredTimeEnd, ct);
            return new { campuses = index.Campuses, areas };
        }, token);
    }

    public async Task<object> SeatsAsync(string areaId, string choice, CancellationToken token)
    {
        ValidateDate(choice);
        if (string.IsNullOrWhiteSpace(areaId)) throw new HenuException(ErrorKind.InvalidConfiguration);
        return await WithAutoLoginAsync<object>(async ct =>
        {
            var config = Current.Config;
            var now = _api.SchoolNow;
            var day = SeatSelector.TargetDate(choice, now);
            var map = await _api.GetSpaceMapAsync(areaId, ct);
            var timing = SeatSelector.ResolveTiming(map, day, now, config.PreferredTimeStart, config.PreferredTimeEnd);
            var seats = (await _api.GetSeatsAsync(areaId, timing, ct)).Select(seat =>
                (!seat.X.HasValue || !seat.Y.HasValue) && map.Coordinates.TryGetValue(seat.Id, out var point)
                    ? seat with { X = point.X, Y = point.Y } : seat);
            return new { seats = seats.Select(seat => new { seat.Id, seat.Number, seat.IsAvailable, seat.X, seat.Y }) };
        }, token);
    }

    public async Task<object> BookAsync(string choice, bool dryRun, CancellationToken token)
    {
        ValidateDate(choice);
        if (Current.Account is null) throw new HenuException(ErrorKind.Authentication);
        var now = _api.SchoolNow;
        if (!dryRun && !Demo && TimeOnly.FromDateTime(now.ToOffset(HenuCrypto.BeijingOffset).DateTime) < AppConfig.EarliestOpenAt)
            throw new HenuException(ErrorKind.BookingTooEarly);
        using var scheduler = new BookingScheduler(_api, Current.Config with { DateChoice = choice, DryRun = dryRun },
            RefreshSessionAsync);
        var result = await scheduler.RunBookingAsync(now, token, Progress);
        await ReportBookingAsync(result, dryRun, token);
        if (!dryRun) await RefreshSeatsAsync(token);
        return new { ok = result.Status is BookingStatus.Success or BookingStatus.AlreadyReserved || result.Seat is not null && dryRun,
            message = BookingMessage(result, dryRun), status = result.Status.ToString(), dryRun,
            seatNumber = result.Seat?.Number };
    }

    public async Task<object> SeatActionAsync(string action, string choice, CancellationToken token)
    {
        ValidateDate(choice);
        var result = await WithAutoLoginAsync<BookingResult>(async ct =>
        {
            var now = _api.SchoolNow;
            var today = SeatSelector.TargetDate("today", now);
            var day = SeatSelector.TargetDate(choice, now);
            var seat = (await _api.GetSubscriptionsAsync(ct)).FirstOrDefault(item => item.Day == day && item.Id.Length > 0)
                ?? throw new HenuException(ErrorKind.Rejected);
            var outcome = action switch
            {
                "away" when day == today && seat.State == ReservationState.InUse => await _api.LeaveAsync(seat.Id, ct),
                "back" when day == today && seat.State == ReservationState.Away => await _api.SigninAsync(seat.Id, ct),
                "leave" when seat.State == ReservationState.Reserved => await _api.CancelAsync(seat.Id, ct),
                "leave" => await _api.CheckoutAsync(seat.Id, ct),
                _ => throw new HenuException(ErrorKind.InvalidConfiguration)
            };
            if (outcome.Status == BookingStatus.Failed && outcome.Error is ErrorKind.Authentication or ErrorKind.DeviceConflict)
                throw new HenuException(outcome.Error);
            return outcome;
        }, token);
        var message = result.Status != BookingStatus.Success ? result.Message : action switch
        {
            "away" => "已暂离，请留意回座时间。",
            "back" => "已回到座位。",
            _ => "已退座。"
        };
        await RecordAsync(result, message, token);
        await RefreshSeatsAsync(token);
        return new { ok = result.Status == BookingStatus.Success, message };
    }

    public async Task<object> ImportAsync(string path, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new HenuException(ErrorKind.InvalidConfiguration);
        path = Path.GetFullPath(path);
        var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;
        var configPath = Path.Combine(folder, "henu-seat-config.json");
        var credentialsPath = Path.Combine(folder, "henu-seat-credentials.json");
        if (File.Exists(path))
        {
            var contents = await SecureStore.ReadJsonAsync<JsonElement>(path, token);
            if (contents.Get("presets").ValueKind == JsonValueKind.Array || contents.Text("passwordDpapi").Length > 0)
                credentialsPath = path;
            else configPath = path;
        }
        if (!File.Exists(configPath) && !File.Exists(credentialsPath))
            throw new HenuException(ErrorKind.InvalidConfiguration);
        var imported = await SecureStore.ImportLegacyCredentialsAsync(credentialsPath, token);
        var config = NormalizeConfig(File.Exists(configPath)
            ? await SecureStore.ImportLegacyConfigAsync(configPath, token) : Current.Config);
        var profile = imported.Profiles.FirstOrDefault(p => p.Id == imported.DefaultProfileId)
            ?? imported.Profiles.FirstOrDefault();
        var current = Current;
        var account = current.Account;
        if (profile is not null)
        {
            var saved = account is { } existing && existing.Profile.Username == profile.Username ? existing : null;
            account = new StoredAccount(profile with
            {
                Id = saved?.Profile.Id ?? Guid.NewGuid().ToString("N"),
                PasswordDpapi = Demo ? "" : profile.PasswordDpapi
            }, saved?.SessionDpapi);
        }
        await SwitchSettingsAsync(current with
        {
            Account = account, ActiveId = null, Accounts = null, Config = config,
            Scheduled = false, Onboarded = account is not null && (config.AreaId.Length > 0 || config.AreaName.Length > 0)
        }, RestoreSession(account), token);
        return new { ok = true, message = "已导入旧版设置。请检查座位和时间，再开启每天定时预约。" };
    }

    public static object SpeedCheck()
    {
        const int runs = 24;
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < runs; i++) _ = HenuCrypto.EncryptV4Payload("{}");
        var encryptUs = clock.Elapsed.TotalMicroseconds / runs;
        double? protectUs = null;
        if (OperatingSystem.IsWindows())
        {
            clock.Restart();
            for (var i = 0; i < runs; i++)
                if (SecureStore.UnprotectHex(SecureStore.ProtectHex("本地速度检查")) != "本地速度检查")
                    throw new HenuException(ErrorKind.VerificationFailed);
            protectUs = clock.Elapsed.TotalMicroseconds / runs;
        }
        var seats = Enumerable.Range(1, 120).Select(number => new Seat($"seat-{number}",
            number.ToString(CultureInfo.InvariantCulture), true)).ToArray();
        var preference = new SeatPreference { Mode = "nearby", SeatNumbers = ["11"] };
        clock.Restart();
        for (var i = 0; i < runs; i++) _ = SeatSelector.Select(seats, preference);
        return new { ok = true, encryptUs, protectUs, selectionUs = clock.Elapsed.TotalMicroseconds / runs };
    }

    public async Task<object> ExecuteAsync(Func<CancellationToken, Task<object>> work, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try { return await work(token); }
        finally { _gate.Release(); }
    }

    private async Task PollAsync()
    {
        try
        {
            await PollOnceAsync();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (await timer.WaitForNextTickAsync(_stop.Token)) await PollOnceAsync();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task PollOnceAsync()
    {
        if (!await _gate.WaitAsync(0, _stop.Token)) return;
        try { await RefreshSeatsAsync(_stop.Token); }
        finally { _gate.Release(); }
    }

    private async Task RefreshSeatsAsync(CancellationToken token)
    {
        if (Current.Account is null) return;
        try
        {
            var reservations = (await WithAutoLoginAsync(ct => _api.GetSubscriptionsAsync(ct), token)).ToArray();
            var current = View;
            if (current.SeatMessage is not null || !reservations.SequenceEqual(current.Reservations))
                UpdateView(view => view with { Reservations = reservations, SeatMessage = null });
        }
        catch (HenuException error)
        {
            var message = ErrorText(error);
            if (View.SeatMessage != message)
                UpdateView(view => view with { SeatMessage = message });
        }
    }

    private DateTimeOffset Next(TimeOnly time)
    {
        var now = _api.SchoolNow.ToOffset(HenuCrypto.BeijingOffset);
        var target = new DateTimeOffset(now.Date + time.ToTimeSpan(), now.Offset);
        return target < now ? target.AddDays(1) : target;
    }

    private void StartSchedule()
    {
        _scheduler.UpdateConfiguration(Current.Config);
        var settings = Current;
        if (_stop.IsCancellationRequested || settings.Account is null
            || (!settings.Scheduled && settings.Config.CheckoutAt is null)) return;
        _scheduleStop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var token = _scheduleStop.Token;
        _scheduledWork = Task.WhenAll(
            settings.Scheduled ? RunScheduleAsync(settings.Config, token) : Task.CompletedTask,
            settings.Config.CheckoutAt is not null ? RunCheckoutAsync(token) : Task.CompletedTask);
    }

    private async Task StopScheduleAsync()
    {
        if (_scheduleStop is not { } stop) return;
        _scheduleStop = null;
        stop.Cancel();
        try { await _scheduledWork; }
        finally { stop.Dispose(); }
    }

    private async Task RunScheduleAsync(AppConfig config, CancellationToken token)
    {
        try
        {
            var target = Next(config.OpenAt);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var result = await _scheduler.RunBookingAsync(target, token, Progress);
                    if (!token.IsCancellationRequested)
                    {
                        await ReportBookingAsync(result, config.DryRun, token);
                        if (!config.DryRun) await RefreshSeatsAsync(token);
                    }
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    await RecordAsync(new(BookingStatus.Failed), ErrorText(error), token);
                }
                target = target.AddDays(1);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task RunCheckoutAsync(CancellationToken token)
    {
        try
        {
            await _scheduler.RunDailyCheckoutAsync(async (result, ct) =>
            {
                if (result.Status != BookingStatus.Skipped)
                {
                    await RecordAsync(result, result.Status == BookingStatus.Success ? "晚上已自动退座。" : result.Message, ct);
                    await RefreshSeatsAsync(ct);
                }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            await RecordAsync(new(BookingStatus.Failed), ErrorText(error), token);
        }
    }

    private void Progress(string message) => Changed?.Invoke("progress", Clean(message));

    private async Task ReportBookingAsync(BookingResult result, bool dryRun, CancellationToken token)
    {
        var message = BookingMessage(result, dryRun);
        await RecordAsync(result, message, token);
        Progress(message);
        if (!dryRun) BookingNotice?.Invoke(message);
    }

    private static string BookingMessage(BookingResult result, bool dryRun) => Clean(result.Status switch
    {
        BookingStatus.Success when result.Seat is { } seat => $"已约到 {seat.Number} 号座。",
        BookingStatus.Skipped when dryRun && result.Seat is { } seat => $"演练完成，选到了 {seat.Number} 号座，未提交预约。",
        _ => result.Message
    });

    private async Task RecordAsync(BookingResult result, string message, CancellationToken token)
    {
        await _recordGate.WaitAsync(token);
        try
        {
            var record = new RunRecord(DateTimeOffset.UtcNow, result.Status, result.Error, Clean(message));
            var records = View.Records.Prepend(record).Take(20).ToArray();
            UpdateView(view => view with { Records = records });
            try { await SecureStore.WriteJsonAsync(_recordsPath, records, token); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        finally { _recordGate.Release(); }
    }

    private static void ValidateDate(string choice)
    {
        if (choice is not ("today" or "tomorrow")) throw new HenuException(ErrorKind.InvalidConfiguration);
    }

    public static string ErrorText(Exception error) => Clean(error switch
    {
        HenuException known => HumanizeError.Translate(known.Kind),
        JsonException or ArgumentException or FormatException or NotSupportedException =>
            HumanizeError.Translate(ErrorKind.InvalidConfiguration),
        OperationCanceledException => HumanizeError.Translate(ErrorKind.Cancelled),
        HttpRequestException => HumanizeError.Translate(ErrorKind.Network),
        CryptographicException => "无法在这台电脑上读取或保存登录信息，请重新登录。",
        IOException or UnauthorizedAccessException => "无法读取或保存本机文件，请检查目录权限。",
        _ => "操作暂时无法完成，请稍后再试。"
    });

    private static string Clean(string message) => SecureStore.SanitizeDiagnosticText(message);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await CancelLoginAsync();
        await StopScheduleAsync();
        await _poll;
        _scheduler.Dispose();
        _api.Dispose();
        _sessionRefreshGate.Dispose();
        _recordGate.Dispose();
        _gate.Dispose();
        _stop.Dispose();
    }
}
