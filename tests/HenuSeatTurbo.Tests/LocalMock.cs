using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

internal sealed class LocalMock : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<Task> _requests = new();
    private readonly Task _accept;
    private readonly Func<HttpListenerContext, CancellationToken, Task> _respond;

    public LocalMock(Func<HttpListenerContext, CancellationToken, Task> respond)
    {
        _respond = respond;
        using var reserver = new TcpListener(IPAddress.Loopback, 0);
        reserver.Start();
        var port = ((IPEndPoint)reserver.LocalEndpoint).Port;
        reserver.Stop();
        Origin = new Uri($"http://127.0.0.1:{port}/");
        _listener.Prefixes.Add(Origin.AbsoluteUri);
        _listener.Start();
        _accept = ServeAsync();
    }

    public Uri Origin { get; }

    private async Task ServeAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var context = await _listener.GetContextAsync();
                _requests.Add(HandleAsync(context));
            }
        }
        catch (HttpListenerException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try { await _respond(context, _stop.Token); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
        catch (HttpListenerException) when (_stop.IsCancellationRequested || !context.Response.OutputStream.CanWrite) { }
        finally
        {
            try { context.Response.Close(); }
            catch (ObjectDisposedException) { }
            catch (HttpListenerException) { }
            catch (InvalidOperationException) { }
        }
    }

    public static async Task<string> BodyAsync(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, request.ContentEncoding);
        return await reader.ReadToEndAsync();
    }

    public static Task JsonAsync(HttpListenerResponse response, object content) =>
        SendAsync(response, JsonSerializer.SerializeToUtf8Bytes(content), "application/json");

    public static Task HtmlAsync(HttpListenerResponse response, string content) =>
        SendAsync(response, Encoding.UTF8.GetBytes(content), "text/html; charset=utf-8");

    public static async Task SendAsync(HttpListenerResponse response, byte[] bytes, string mediaType)
    {
        response.ContentType = mediaType;
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Close();
        await _accept;
        await Task.WhenAll(_requests);
        _stop.Dispose();
    }
}
