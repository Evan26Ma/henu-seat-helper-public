using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HenuSeatTurbo.Core;

internal static class AuthTests
{
    private const string Username = "mock-student";
    private const string Password = "测试Pass!";
    private const string Salt = "0123456789abcdef";
    private static readonly byte[] Picture = [137, 80, 78, 71, 13, 10, 26, 10];

    public static async Task WithoutCaptcha()
    {
        await using var server = new CasMock(needCaptcha: false);
        var session = await server.Client.LoginAsync(Username, Password);
        Check.Equal("mock-token", session.Token);
        Check.Equal("""{"name":"测试"}""", session.UserInfo);
        Check.Equal("cookie-value", session.Cookies.Single(cookie => cookie.Name == "seat-session").Value);
        Check.Equal(1, server.Posts);
        Check.Equal(0, server.Images);
    }

    public static async Task WithCaptcha()
    {
        await using var server = new CasMock(needCaptcha: true);
        var imageReady = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var login = server.Client.LoginAsync(Username, Password, (bytes, _) =>
        {
            imageReady.TrySetResult(bytes);
            return answer.Task;
        });
        var image = await imageReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check.True(image.SequenceEqual(Picture));
        Check.Equal(0, server.Posts);
        Check.True(!login.IsCompleted);
        answer.SetResult("A123");
        Check.Equal("mock-token", (await login).Token);
        Check.Equal(1, server.Images);
        Check.Equal(1, server.Posts);
    }

    public static async Task WrongPassword()
    {
        await using var server = new CasMock(needCaptcha: false, reject: true);
        var error = await Check.ErrorAsync(ErrorKind.PasswordRejected, () => server.Client.LoginAsync(Username, Password));
        Check.True(error.Message.Contains("学号、密码"));
        Check.Equal(1, server.Posts);
    }

    public static async Task BrowserFallback()
    {
        await using var server = new CasMock(needCaptcha: true, slider: true);
        var fallback = new StubFallback();
        var client = new CasAuthClient(server.Cas, server.Service, fallback: fallback);
        Check.Equal("browser-token", (await client.LoginAsync(Username, Password)).Token);
        Check.Equal(server.Service, fallback.Service);
        Check.Equal(0, server.Posts);
        Check.Equal(0, server.Images);
    }

    public static async Task RealCasTokenExchange()
    {
        LocalMock? service = null;
        var userCalls = 0;
        service = new LocalMock(async (context, _) =>
        {
            var path = context.Request.Url?.AbsolutePath;
            if (path == "/v4/login/cas")
            {
                Check.Equal("ST-mock", context.Request.QueryString["ticket"]);
                context.Response.Redirect(new Uri(service!.Origin, "/h5/#/cas?cas=cas-code-123").AbsoluteUri);
            }
            else if (path == "/v4/login/user" && context.Request.HttpMethod == "POST")
            {
                Interlocked.Increment(ref userCalls);
                var body = JsonDocument.Parse(await LocalMock.BodyAsync(context.Request));
                Check.Equal("cas-code-123", body.RootElement.GetProperty("cas").GetString());
                context.Response.AppendHeader("Set-Cookie", "seat-session=v4-cookie; Path=/; HttpOnly");
                await LocalMock.JsonAsync(context.Response, new
                {
                    code = 0,
                    data = new { member = new { token = "v4-real-token", user_no = "2026123456" } }
                });
            }
            else throw new InvalidOperationException($"未预期的预约服务请求 {path}");
        });
        await using var _ = service;
        var serviceUri = new Uri(service.Origin, "/v4/login/cas");
        await using var cas = new LocalMock(async (context, _) =>
        {
            var request = context.Request;
            if (request.Url?.AbsolutePath == "/authserver/login" && request.HttpMethod == "GET")
            {
                Check.Equal(serviceUri.AbsoluteUri, request.QueryString["service"]);
                context.Response.AppendHeader("Set-Cookie", "JSESSIONID=cas-id; Path=/authserver; HttpOnly");
                await LocalMock.HtmlAsync(context.Response, $$"""
                    <form id="loginFromId" action="/authserver/login" method="post">
                      <input type="hidden" name="execution" value="e1s1">
                      <input type="hidden" id="pwdEncryptSalt" value="{{Salt}}">
                      <input type="hidden" name="_eventId" value="submit">
                    </form>
                    <script>var captchaSwitch = "1";</script>
                    """);
            }
            else if (request.Url?.AbsolutePath == "/authserver/checkNeedCaptcha.htl")
                await LocalMock.JsonAsync(context.Response, new { isNeed = false });
            else if (request.Url?.AbsolutePath == "/authserver/login" && request.HttpMethod == "POST")
            {
                Check.Equal(serviceUri.AbsoluteUri, request.QueryString["service"]);
                var form = (await LocalMock.BodyAsync(request)).Split('&')
                    .Select(item => item.Split('=', 2))
                    .ToDictionary(item => WebUtility.UrlDecode(item[0]), item => WebUtility.UrlDecode(item[1]));
                Check.True(!form.ContainsKey("pwdEncryptSalt"));
                Check.True(!form.ContainsKey("captchaSwitch"));
                context.Response.Redirect(serviceUri.AbsoluteUri + "?ticket=ST-mock");
            }
            else throw new InvalidOperationException($"未预期的 CAS 请求 {request.Url?.AbsolutePath}");
        });

        var client = new CasAuthClient(new Uri(cas.Origin, "/authserver/"), serviceUri);
        var session = await client.LoginAsync(Username, Password);
        Check.Equal("v4-real-token", session.Token);
        Check.True(session.UserInfo?.Contains("2026123456") == true);
        Check.Equal("v4-cookie", session.Cookies.Single(c => c.Name == "seat-session").Value);
        Check.Equal(1, Volatile.Read(ref userCalls));
    }

    private sealed class StubFallback : ICasLoginFallback
    {
        public Uri? Service { get; private set; }
        public Task<SavedSession> LoginAsync(Uri service, CancellationToken cancellationToken)
        {
            Service = service;
            return Task.FromResult(new SavedSession("browser-token", [], null, DateTimeOffset.UtcNow));
        }
    }

    private sealed class CasMock : IAsyncDisposable
    {
        private readonly LocalMock _cas;
        private readonly LocalMock _service;
        private int _images;
        private int _posts;
        public CasAuthClient Client { get; }
        public int Images => Volatile.Read(ref _images);
        public int Posts => Volatile.Read(ref _posts);
        public Uri Cas => new(_cas.Origin, "/authserver/");
        public Uri Service => new(_service.Origin, "/h5/");

        public CasMock(bool needCaptcha, bool reject = false, bool slider = false)
        {
            _service = new((context, _) =>
            {
                Check.Equal("/h5/", context.Request.Url?.AbsolutePath);
                context.Response.AppendHeader("Set-Cookie", "seat-session=cookie-value; Path=/; HttpOnly");
                return LocalMock.HtmlAsync(context.Response,
                    """<script>sessionStorage.setItem('token', 'mock-token'); sessionStorage.setItem('UserInfo','{"name":"测试"}');</script>""");
            });
            _cas = new(async (context, _) =>
            {
                var request = context.Request;
                switch (request.Url?.AbsolutePath)
                {
                    case "/authserver/login" when request.HttpMethod == "GET":
                        Check.Equal(Service.AbsoluteUri, request.QueryString["service"]);
                        context.Response.AppendHeader("Set-Cookie", "cas-session=cas-value; Path=/authserver; HttpOnly");
                        await LocalMock.HtmlAsync(context.Response, $$"""
                            <form id="other"><input type="hidden" name="invalid" value="1"></form>
                            <form id="loginForm" method=post>
                              <input value='side&amp;one' name='execution' type='hidden'>
                              <input id='pwdEncryptSalt' value='{{Salt}}' type='hidden'>
                              <input name="captchaSwitch" type="hidden" value="{{(slider ? 2 : 1)}}">
                              <input type="hidden" name="password" id="saltPassword" value="">
                              <input type="hidden" name="_eventId" value="submit">
                            </form>
                            """);
                        break;
                    case "/authserver/checkNeedCaptcha.htl":
                        Check.Equal(Username, request.QueryString["username"]);
                        Check.True(request.Headers["Cookie"]?.Contains("cas-session=cas-value") == true);
                        await LocalMock.JsonAsync(context.Response, new { isNeed = needCaptcha });
                        break;
                    case "/authserver/getCaptcha.htl":
                        Interlocked.Increment(ref _images);
                        await LocalMock.SendAsync(context.Response, Picture, "image/png");
                        break;
                    case "/authserver/login" when request.HttpMethod == "POST":
                        Interlocked.Increment(ref _posts);
                        var form = (await LocalMock.BodyAsync(request)).Split('&')
                            .Select(item => item.Split('=', 2))
                            .ToDictionary(item => WebUtility.UrlDecode(item[0]), item => WebUtility.UrlDecode(item[1]));
                        Check.Equal(Username, form["username"]);
                        Check.Equal("side&one", form["execution"]);
                        Check.Equal("submit", form["_eventId"]);
                        Check.True(Convert.FromBase64String(form["password"]).Length >= 80);
                        // CBC can recover all secret blocks without knowing the random first-block IV.
                        using (var aes = Aes.Create())
                        {
                            aes.Key = Encoding.UTF8.GetBytes(Salt);
                            var plain = aes.DecryptCbc(Convert.FromBase64String(form["password"]), new byte[16]);
                            Check.Equal(Password, Encoding.UTF8.GetString(plain.AsSpan(64)));
                        }
                        if (needCaptcha) Check.Equal("A123", form["captcha"]);
                        if (reject)
                            await LocalMock.HtmlAsync(context.Response, """<div id="showErrorTip">bad credentials</div>""");
                        else
                            context.Response.Redirect(Service.AbsoluteUri);
                        break;
                    default:
                        throw new InvalidOperationException("CAS Mock 收到未定义的路由。");
                }
            });
            Client = new(Cas, Service);
        }

        public async ValueTask DisposeAsync()
        {
            await _cas.DisposeAsync();
            await _service.DisposeAsync();
        }
    }
}
