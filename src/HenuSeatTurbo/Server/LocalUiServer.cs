using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HenuSeatTurbo.Core;
using HenuSeatTurbo.Platform;

namespace HenuSeatTurbo.Server;

public sealed class LocalUiServer : IAsyncDisposable
{
    public const int DefaultPort = 18788;
    public const string Version = "2.0.0";
    private const int BodyLimit = 64 * 1024;
    private const string SecurityPolicy = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Converters = { new WallClockConverter() } };
    private static readonly Lazy<byte[]> Home = new(() =>
    {
        using var resource = typeof(LocalUiServer).Assembly.GetManifestResourceStream("HenuSeatTurbo.Ui.index.html")
            ?? throw new InvalidOperationException();
        using var content = new MemoryStream();
        resource.CopyTo(content);
        return content.ToArray();
    });

    private readonly AppController _app;
    private readonly Action _focus;
    private readonly bool _desktop;
    private readonly HttpListener? _http;
    private readonly HttpMessageInvoker? _benchmarkSchool;
    private readonly TcpListener? _tcp;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<long, Task> _requests = new();
    private readonly ConcurrentDictionary<Channel<(string Kind, string Message)>, byte> _listeners = new();
    private readonly Task _serve;
    private long _sequence;

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}/";
    public double StartupMs { get; }
    internal bool UsesHttpListener => _http is not null;

    public LocalUiServer(AppController app, int preferredPort = DefaultPort, Action? focus = null,
        bool desktop = false, Stopwatch? startup = null)
        : this(app, preferredPort, focus, desktop, startup, null) { }

    internal LocalUiServer(AppController app, HttpMessageInvoker benchmarkSchool)
        : this(app, 0, null, false, null, benchmarkSchool) { }

    private LocalUiServer(AppController app, int preferredPort, Action? focus, bool desktop,
        Stopwatch? startup, HttpMessageInvoker? benchmarkSchool)
    {
        _app = app;
        _benchmarkSchool = benchmarkSchool;
        _focus = focus ?? (() => { });
        _desktop = desktop;
        startup ??= Stopwatch.StartNew();
        var port = preferredPort;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (!TryReserve(port, out var reservation))
            {
                port = 0;
                continue;
            }
            port = ((IPEndPoint)reservation.LocalEndpoint).Port;
            reservation.Stop();
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                listener.Start();
                _http = listener;
                break;
            }
            catch (HttpListenerException)
            {
                listener.Close();
                // Reuse the same port to preserve the browser's local storage.
                if (TryReserve(port, out var direct))
                {
                    _tcp = direct;
                    break;
                }
                port = 0;
            }
            catch (PlatformNotSupportedException)
            {
                listener.Close();
                if (!TryReserve(port, out var direct)) { port = 0; continue; }
                _tcp = direct;
                break;
            }
        }
        if (_http is null && _tcp is null)
        {
            if (!TryReserve(0, out var direct)) throw new IOException();
            _tcp = direct;
            port = ((IPEndPoint)direct.LocalEndpoint).Port;
        }
        Port = port;
        StartupMs = startup.Elapsed.TotalMilliseconds;
        _app.Changed += Broadcast;
        _serve = ServeAsync();
    }

    private static bool TryReserve(int port, out TcpListener listener)
    {
        listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        try { listener.Start(); return true; }
        catch (SocketException) { listener.Stop(); return false; }
    }

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (_http is not null)
                {
                    var context = await _http.GetContextAsync();
                    Track(HandleListenerAsync(context));
                }
                else
                {
                    var client = await _tcp!.AcceptTcpClientAsync(_stop.Token);
                    Track(HandleSocketAsync(client));
                }
            }
        }
        catch (Exception error) when (_stop.IsCancellationRequested && error is
            (HttpListenerException or ObjectDisposedException or OperationCanceledException or SocketException)) { }
    }

    private void Track(Task work)
    {
        var id = Interlocked.Increment(ref _sequence);
        _requests[id] = work;
        _ = RetireAsync(id, work);
    }

    private async Task RetireAsync(long id, Task work)
    {
        try { await work; }
        catch (Exception) { /* A disconnected client cannot receive an error response. */ }
        finally { _requests.TryRemove(id, out _); }
    }

    private sealed record Request(string Method, Uri Target, string? Host, string? Origin,
        string? FetchSite, string? ContentType, Stream Body, long Length, bool Loopback, string? Authorization);

    private delegate Task Respond(int status, string contentType, byte[]? body,
        Func<Stream, CancellationToken, Task>? stream);

    private async Task HandleListenerAsync(HttpListenerContext context)
    {
        var input = context.Request;
        using var output = context.Response;
        var request = new Request(input.HttpMethod, input.Url ?? new Uri(Url), input.Headers["Host"],
            input.Headers["Origin"], input.Headers["Sec-Fetch-Site"], input.ContentType, input.InputStream,
            input.ContentLength64, input.RemoteEndPoint is { } remote && IPAddress.IsLoopback(remote.Address),
            input.Headers["Authorization"]);
        await HandleAsync(request, async (status, contentType, body, stream) =>
        {
            output.StatusCode = status;
            output.ContentType = contentType;
            output.Headers["Cache-Control"] = "no-store";
            output.Headers["X-Content-Type-Options"] = "nosniff";
            output.Headers["Content-Security-Policy"] = SecurityPolicy;
            output.Headers["Referrer-Policy"] = "no-referrer";
            if (stream is not null)
            {
                output.SendChunked = true;
                await stream(output.OutputStream, _stop.Token);
            }
            else
            {
                output.ContentLength64 = body!.Length;
                await output.OutputStream.WriteAsync(body, _stop.Token);
            }
        });
    }

    private async Task HandleSocketAsync(TcpClient client)
    {
        using (client)
        using (var network = client.GetStream())
        using (var input = new BufferedStream(network, 4096))
        {
            async Task Reply(int status, string contentType, byte[]? body, Func<Stream, CancellationToken, Task>? stream)
            {
                var length = body is null ? "" : $"Content-Length: {body.Length}\r\n";
                var headers = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: {contentType}\r\n"
                    + length + "Connection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n"
                    + $"Content-Security-Policy: {SecurityPolicy}\r\nReferrer-Policy: no-referrer\r\n\r\n";
                await network.WriteAsync(Encoding.ASCII.GetBytes(headers), _stop.Token);
                if (stream is not null) await stream(network, _stop.Token);
                else await network.WriteAsync(body!, _stop.Token);
            }

            Request request;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(8));
            try { request = await ReadSocketRequestAsync(input, deadline.Token); }
            catch (InvalidDataException)
            {
                await Reply(400, "text/plain; charset=utf-8", Encoding.UTF8.GetBytes("请求格式有误。"), null);
                return;
            }
            await HandleAsync(request, Reply);
        }
    }

    private async Task<Request> ReadSocketRequestAsync(Stream input, CancellationToken token)
    {
        const int headerLimit = 16 * 1024;
        var headers = new List<byte>();
        var buffer = new byte[1];
        while (headers.Count < headerLimit)
        {
            if (await input.ReadAsync(buffer, token) == 0) throw new InvalidDataException();
            headers.Add(buffer[0]);
            var size = headers.Count;
            if (size >= 4 && headers[size - 4] == 13 && headers[size - 3] == 10
                && headers[size - 2] == 13 && headers[size - 1] == 10) break;
        }
        if (headers.Count >= headerLimit) throw new InvalidDataException();
        var lines = Encoding.Latin1.GetString(headers.ToArray()).Split("\r\n", StringSplitOptions.None);
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[2] != "HTTP/1.1" || !first[1].StartsWith('/')
            || first[1].StartsWith("//", StringComparison.Ordinal) || first[1].Contains('\\')
            || !Uri.TryCreate(Url.TrimEnd('/') + first[1], UriKind.Absolute, out var target))
            throw new InvalidDataException();
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1).Take(lines.Length - 3))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0 || !fields.TryAdd(line[..separator].Trim(), line[(separator + 1)..].Trim()))
                throw new InvalidDataException();
        }
        var length = 0;
        if (fields.ContainsKey("Transfer-Encoding") || fields.ContainsKey("Expect")
            || fields.TryGetValue("Content-Length", out var sizeText)
            && (!int.TryParse(sizeText, out length) || length is < 0 or > BodyLimit))
            throw new InvalidDataException();
        var body = new byte[length];
        await input.ReadExactlyAsync(body, token);
        return new(first[0], target, fields.GetValueOrDefault("Host"), fields.GetValueOrDefault("Origin"),
            fields.GetValueOrDefault("Sec-Fetch-Site"), fields.GetValueOrDefault("Content-Type"),
            new MemoryStream(body, writable: false), length, true, fields.GetValueOrDefault("Authorization"));
    }

    private async Task HandleAsync(Request request, Respond respond)
    {
        Task JsonReply(int status, object payload) =>
            respond(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(payload, Json), null);

        var ipHost = $"127.0.0.1:{Port}";
        var localHost = $"localhost:{Port}";
        if (!request.Loopback || !(string.Equals(request.Host, ipHost, StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Host, localHost, StringComparison.OrdinalIgnoreCase)))
        {
            await JsonReply(403, new { ok = false, message = "请从本机打开座位助手。" });
            return;
        }

        if (request.Method is "POST" or "PUT" or "DELETE")
        {
            if (request.Origin is not null && request.Origin != "http://" + ipHost && request.Origin != "http://" + localHost
                || request.FetchSite == "cross-site")
            {
                await JsonReply(403, new { ok = false, message = "已拦截其他网页发来的操作，请回到座位助手再试。" });
                return;
            }
        }

        if (_benchmarkSchool is not null)
        {
            await HandleBenchmarkRequestAsync(request, respond);
            return;
        }

        var route = (request.Method, request.Target.AbsolutePath);
        var query = ParseQuery(request.Target.Query);
        var started = Stopwatch.GetTimestamp();
        object? result;
        try
        {
            switch (route)
            {
                case ("GET", "/"):
                    await respond(200, "text/html; charset=utf-8", Home.Value, null);
                    return;
                case ("GET", "/api/health"):
                    result = new { ok = true, mode = _app.Demo ? "demo" : "live", port = Port, version = Version, startupMs = StartupMs };
                    break;
                case ("GET", "/api/state"): result = _app.State(); break;
                case ("GET", "/api/account"): result = new { account = _app.Account() }; break;
                case ("GET", "/api/events"):
                    await respond(200, "text/event-stream; charset=utf-8", null, EventsAsync);
                    return;
                case ("GET", "/api/auth/captcha"):
                    if (_app.Captcha is not { } image)
                    {
                        await JsonReply(404, new { ok = false, message = "现在没有需要填写的验证码。" });
                        return;
                    }
                    var type = image.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }) ? "image/png" : "image/jpeg";
                    await respond(200, type, image, null);
                    return;
                case ("GET", "/api/areas"):
                    result = await Execute(token => _app.AreasAsync(query.GetValueOrDefault("dateChoice", "tomorrow"), token));
                    break;
                case ("GET", "/api/seats"):
                    result = await Execute(token => _app.SeatsAsync(query.GetValueOrDefault("areaId", ""),
                        query.GetValueOrDefault("dateChoice", "tomorrow"), token));
                    break;
                case ("GET", "/api/speed-check"):
                    result = new { ok = true, local = AppController.SpeedCheck(), responseMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds };
                    break;
                case ("POST", "/api/focus"):
                    _focus();
                    result = new { ok = true };
                    break;
                case ("POST", "/api/auth/login"):
                case ("POST", "/api/auth/edge-login"):
                case ("POST", "/api/auth/logout"):
                case ("POST", "/api/config"):
                case ("POST", "/api/book-now"):
                case ("POST", "/api/dry-run"):
                case ("POST", "/api/schedule/toggle"):
                case ("POST", "/api/seat-action"):
                case ("POST", "/api/import-legacy"):
                case ("POST", "/api/system/autostart"):
                case ("POST", "/api/system/shortcut"):
                    using (var body = await ReadBodyAsync(request, _stop.Token))
                        result = await Execute(token => DispatchPostAsync(route.Item2, body.RootElement, token));
                    break;
                default:
                    await JsonReply(404, new { ok = false, message = "这里没有可用的功能。" });
                    return;
            }
        }
        catch (Exception error)
        {
            await JsonReply(error is JsonException or HenuException or ArgumentException ? 400 : 500,
                new { ok = false, message = AppController.ErrorText(error) });
            return;
        }
        await JsonReply(200, result);
    }

    private async Task HandleBenchmarkRequestAsync(Request request, Respond respond)
    {
        var path = request.Target.AbsolutePath;
        if (request.Method != "POST" || path is not ("/v4/index/subscribe" or "/v4/space/index"
            or "/v4/space/pick" or "/v4/Space/map" or "/v4/Space/seat" or "/v4/space/confirm"))
        {
            await respond(404, "application/json", "{}"u8.ToArray(), null);
            return;
        }
        if (request.Authorization is not { } authorization || !authorization.StartsWith("bearerbenchmark-", StringComparison.Ordinal))
        {
            await respond(401, "application/json", "{}"u8.ToArray(), null);
            return;
        }

        using var body = await ReadBodyAsync(request, _stop.Token);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri("https://demo.invalid" + path))
        {
            Content = new StringContent(body.RootElement.GetRawText(), Encoding.UTF8, "application/json")
        };
        message.Headers.TryAddWithoutValidation("Authorization", authorization);
        using var response = await _benchmarkSchool!.SendAsync(message, _stop.Token);
        await respond((int)response.StatusCode, "application/json; charset=utf-8",
            await response.Content.ReadAsByteArrayAsync(_stop.Token), null);
    }

    private Task<object> Execute(Func<CancellationToken, Task<object>> work) => _app.ExecuteAsync(work, _stop.Token);

    private async Task<object> DispatchPostAsync(string path, JsonElement body, CancellationToken token)
    {
        var choice = body.Text("dateChoice") is { Length: > 0 } selected ? selected : "today";
        switch (path)
        {
            case "/api/auth/login":
                return await _app.LoginAsync(body.Text("username", "studentId"), body.Text("password"), body.Text("captcha"), token);
            case "/api/auth/edge-login":
                return await _app.EdgeLoginAsync(body.Text("username", "studentId"), token);
            case "/api/auth/logout":
                return await _app.SignOutAsync(token);
            case "/api/config":
                var config = body.Get("config") is { ValueKind: JsonValueKind.Object } nested ? nested : body;
                return await _app.ConfigureAsync(config.Deserialize<AppConfig>(Json) ?? throw new JsonException(),
                    Boolean(body, "completeOnboarding") ?? false, Boolean(body, "scheduleEnabled"), token);
            case "/api/book-now":
            case "/api/dry-run":
                return await _app.BookAsync(choice, path == "/api/dry-run" || Boolean(body, "dryRun") == true, token);
            case "/api/schedule/toggle":
                return await _app.ToggleAsync(Boolean(body, "enabled") ?? throw new JsonException(), token);
            case "/api/seat-action":
                return await _app.SeatActionAsync(body.Text("action"), choice, token);
            case "/api/import-legacy":
                return await _app.ImportAsync(body.Text("path"), token);
            case "/api/system/autostart":
                if (!_desktop || _app.Demo) return new { ok = false, message = "当前模式不能修改开机设置。" };
                WindowsIntegration.SetAutoStart(Boolean(body, "enabled") ?? throw new JsonException(), _app.DataDirectory);
                Broadcast("state", "");
                return new { ok = true, message = "开机设置已更新。" };
            case "/api/system/shortcut":
                if (!_desktop || _app.Demo) return new { ok = false, message = "当前模式不能修改桌面。" };
                await WindowsIntegration.CreateDesktopShortcut(_app.DataDirectory, token);
                return new { ok = true, message = "已在桌面放好快捷图标。" };
            default: throw new HenuException(ErrorKind.InvalidConfiguration);
        }
    }

    private sealed class WallClockConverter : JsonConverter<TimeOnly>
    {
        public override TimeOnly Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String && TimeOnly.TryParseExact(reader.GetString(),
                ["HH:mm", "HH:mm:ss", "HH:mm:ss.FFFFFFF"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
                ? value : throw new JsonException();

        public override void Write(Utf8JsonWriter writer, TimeOnly value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
    }

    private static bool? Boolean(JsonElement body, string name) => body.Get(name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Undefined => null,
        _ => throw new JsonException()
    };

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var fields = System.Web.HttpUtility.ParseQueryString(query);
        return fields.AllKeys.OfType<string>().ToDictionary(key => key, key => fields[key] ?? "");
    }

    private static async Task<JsonDocument> ReadBodyAsync(Request request, CancellationToken stop)
    {
        if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase)
            || request.Length > BodyLimit) throw new JsonException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        using var content = new MemoryStream();
        var bytes = new byte[4096];
        int count;
        while ((count = await request.Body.ReadAsync(bytes, timeout.Token)) > 0)
        {
            if (content.Length + count > BodyLimit) throw new JsonException();
            content.Write(bytes, 0, count);
        }
        var document = JsonDocument.Parse(content.ToArray());
        if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
        document.Dispose();
        throw new JsonException();
    }

    private void Broadcast(string kind, string message)
    {
        foreach (var listener in _listeners.Keys) listener.Writer.TryWrite((kind, message));
    }

    private async Task EventsAsync(Stream stream, CancellationToken token)
    {
        var channel = Channel.CreateBounded<(string Kind, string Message)>(
            new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });
        _listeners.TryAdd(channel, 0);
        async Task Frame(string text)
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(text), token);
            await stream.FlushAsync(token);
        }
        try
        {
            await Frame("event: ready\ndata: {}\n\n");
            await Frame($"event: state\ndata: {JsonSerializer.Serialize(_app.State(), Json)}\n\n");
            while (!token.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(token);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(12));
                try
                {
                    var item = await channel.Reader.ReadAsync(heartbeat.Token);
                    var payload = item.Kind == "state" ? _app.State() : new { message = item.Message };
                    await Frame($"event: {item.Kind}\ndata: {JsonSerializer.Serialize(payload, Json)}\n\n");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    await Frame(": 等候更新\n\n");
                }
            }
        }
        catch (Exception error) when (error is IOException or HttpListenerException or OperationCanceledException or ObjectDisposedException) { }
        finally { _listeners.TryRemove(channel, out _); }
    }

    public async ValueTask DisposeAsync()
    {
        _app.Changed -= Broadcast;
        _stop.Cancel();
        _http?.Close();
        _tcp?.Stop();
        await _serve;
        try { await Task.WhenAll(_requests.Values); }
        catch (Exception) { /* A request may have been interrupted by shutdown. */ }
        _stop.Dispose();
    }
}
