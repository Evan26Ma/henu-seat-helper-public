using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace HenuSeatTurbo.Core;

public sealed class EdgeCdpLoginFallback(string profileRoot, string? sessionPath = null) : ICasLoginFallback
{
    public async Task<SavedSession> LoginAsync(Uri service, CancellationToken cancellationToken)
    {
        var edge = FindEdge() ?? throw new HenuException(ErrorKind.BrowserMissing);
        var profile = Path.Combine(Path.GetFullPath(profileRoot), "edge-" + Guid.NewGuid().ToString("N"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        Process? process = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(profile);
            var port = FindFreePort();
            var debugger = new Uri($"http://127.0.0.1:{port}");
            var target = service.IsDefaultPort && string.Equals(service.Host, HenuApiClient.SchoolOrigin.Host, StringComparison.OrdinalIgnoreCase)
                ? new Uri(HenuApiClient.SchoolOrigin, "/v4/login/cas")
                : service;
            var landingPath = service.AbsolutePath.Equals("/v4/login/cas", StringComparison.OrdinalIgnoreCase)
                ? "/h5/"
                : service.AbsolutePath;
            var start = new ProcessStartInfo(edge) { UseShellExecute = false };
            start.Environment["TEMP"] = profile;
            start.Environment["TMP"] = profile;
            start.ArgumentList.Add("--app=" + target.AbsoluteUri);
            start.ArgumentList.Add($"--remote-debugging-port={port}");
            start.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
            start.ArgumentList.Add("--proxy-bypass-list=127.0.0.1;localhost;<-loopback>;*.henu.edu.cn");
            start.ArgumentList.Add("--user-data-dir=" + profile);
            start.ArgumentList.Add("--no-first-run");
            start.ArgumentList.Add("--disable-gpu");
            start.ArgumentList.Add("--no-default-browser-check");
            start.ArgumentList.Add("--disable-sync");
            start.ArgumentList.Add("--disable-extensions");
            start.ArgumentList.Add("--disable-background-mode");
            start.ArgumentList.Add("--disable-features=msEdgeSidebarV2,msEdgeSync,msImplicitSignIn,AutoDarkModeForWebContents");
            process = Process.Start(start) ?? throw new HenuException(ErrorKind.BrowserFailed);

            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                { Timeout = TimeSpan.FromSeconds(3) };
            using var cdp = new CdpConnection();
            await cdp.ConnectAsync(await WaitForTargetAsync(http, debugger, process, token), token);

            try
            {
                var expectedOrigin = JsonSerializer.Serialize(service.GetLeftPart(UriPartial.Authority));
                var expectedPath = JsonSerializer.Serialize(landingPath);
                var expression = $$"""
                    location.origin === {{expectedOrigin}} && location.pathname.startsWith({{expectedPath}})
                    ? ({url:location.href,token:sessionStorage.getItem('token'),userInfo:sessionStorage.getItem('UserInfo')})
                    : null
                    """;
                while (!token.IsCancellationRequested)
                {
                    var result = await cdp.CallAsync("Runtime.evaluate", new
                    {
                        expression,
                        returnByValue = true
                    }, token, allowError: true);
                    var storage = result.Get("result").Get("value");
                    if (Uri.TryCreate(storage.Text("url"), UriKind.Absolute, out var current)
                        && CasAuthClient.SameOrigin(current, service)
                        && current.AbsolutePath.StartsWith(landingPath, StringComparison.Ordinal)
                        && storage.Text("token") is { Length: > 0 } sessionToken)
                    {
                        var cookies = await cdp.CallAsync("Network.getAllCookies", new { }, token);
                        var session = new SavedSession(sessionToken, ReadCookies(cookies.Get("cookies"), service),
                            storage.Text("userInfo") is { Length: > 0 } info ? info : null, DateTimeOffset.UtcNow);
                        if (sessionPath is not null) await SecureStore.SaveSessionAsync(sessionPath, session, token);
                        return session;
                    }
                    await Task.Delay(400, token);
                }

                throw new OperationCanceledException(token);
            }
            finally
            {
                using var closeDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await cdp.CallAsync("Browser.close", new { }, closeDeadline.Token); }
                catch (Exception error) when (error is WebSocketException or OperationCanceledException
                    or HenuException or InvalidOperationException or IOException or JsonException) { }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HenuException(ErrorKind.BrowserFailed);
        }
        catch (Exception error) when (error is Win32Exception or IOException or HttpRequestException
            or WebSocketException or JsonException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            throw new HenuException(ErrorKind.BrowserFailed);
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited && process.CloseMainWindow()) process.WaitForExit(1000);
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(1000);
                    }
                }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
                process.Dispose();
            }
            try { if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<Uri> WaitForTargetAsync(HttpClient http, Uri debugger, Process process, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var discoveryToken = deadline.Token;
        var targets = new Uri(debugger, "/json/list");
        while (true)
        {
            discoveryToken.ThrowIfCancellationRequested();
            if (process.HasExited && process.ExitCode != 0)
                throw new HenuException(ErrorKind.BrowserFailed);

            try
            {
                using var document = JsonDocument.Parse(await http.GetStringAsync(targets, discoveryToken));
                if (SelectDebugTarget(document.RootElement, debugger.Port) is { } target)
                    return target;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!discoveryToken.IsCancellationRequested) { }
            await Task.Delay(250, discoveryToken);
        }
    }

    internal static Uri? SelectDebugTarget(JsonElement pages, int port)
    {
        var socketPrefix = $"ws://127.0.0.1:{port}/";
        foreach (var page in pages.Items())
        {
            var url = page.Text("url");
            if (page.Text("type") == "page"
                && (url?.StartsWith("http://", StringComparison.OrdinalIgnoreCase) == true
                    || url?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true)
                && page.Text("webSocketDebuggerUrl") is { } socketUrl
                && socketUrl.StartsWith(socketPrefix, StringComparison.OrdinalIgnoreCase)
                && Uri.TryCreate(socketUrl, UriKind.Absolute, out var target)
                && target.AbsolutePath.Length > 1)
                return target;
        }

        return null;
    }

    private static List<SavedCookie> ReadCookies(JsonElement values, Uri service)
    {
        var result = new List<SavedCookie>();
        var now = DateTimeOffset.UtcNow;
        foreach (var item in values.Items())
        {
            if (!CasAuthClient.IsSessionCookie(item.Text("domain"), service)) continue;
            var seconds = item.Coordinate("expires");
            DateTimeOffset? expiry = seconds is > 0 and < 253402300800
                ? DateTimeOffset.FromUnixTimeSeconds((long)seconds.Value) : null;
            if (expiry <= now) continue;
            result.Add(new(item.Text("name"), item.Text("value"), item.Text("domain"), item.Text("path"),
                expiry, item.Text("secure") == "1", item.Text("httpOnly") == "1"));
        }
        return result;
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    internal static string? FindEdge()
    {
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
        {
            if (folder.Length == 0) continue;
            var path = Path.Combine(folder, "Microsoft", "Edge", "Application", "msedge.exe");
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private sealed class CdpConnection : IDisposable
    {
        private readonly ClientWebSocket _socket = new();
        private readonly byte[] _buffer = new byte[8192];
        private int _nextId;

        public Task ConnectAsync(Uri uri, CancellationToken token)
        {
            _socket.Options.Proxy = null;
            return _socket.ConnectAsync(uri, token);
        }

        public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token, bool allowError = false)
        {
            var id = ++_nextId;
            var command = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
            await _socket.SendAsync(command.AsMemory(), WebSocketMessageType.Text, true, token);
            while (true)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult fragment;
                do
                {
                    fragment = await _socket.ReceiveAsync(_buffer.AsMemory(), token);
                    if (fragment.MessageType != WebSocketMessageType.Text || message.Length + fragment.Count > 4 * 1024 * 1024)
                        throw new HenuException(ErrorKind.BrowserFailed);
                    message.Write(_buffer, 0, fragment.Count);
                } while (!fragment.EndOfMessage);

                using var response = JsonDocument.Parse(message.ToArray());
                var root = response.RootElement;
                if (root.Integer("id") != id) continue;
                if (!allowError && root.Get("error").ValueKind != JsonValueKind.Undefined)
                    throw new HenuException(ErrorKind.BrowserFailed);
                return root.Get("result").Clone();
            }
        }

        public void Dispose() => _socket.Dispose();
    }
}
