using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HenuSeatTurbo.Core;

public interface ICasLoginFallback
{
    Task<SavedSession> LoginAsync(Uri service, CancellationToken cancellationToken);
}

public sealed partial class CasAuthClient
{
    private readonly Uri _casBase;
    private readonly Uri _service;
    private readonly HttpMessageHandler? _handler;
    private readonly ICasLoginFallback? _fallback;
    private readonly TimeProvider _clock;

    public CasAuthClient(Uri? casBase = null, Uri? service = null, HttpMessageHandler? handler = null,
        ICasLoginFallback? fallback = null, TimeProvider? clock = null)
    {
        _casBase = casBase ?? new Uri("https://ids.henu.edu.cn/authserver/");
        _service = service ?? new Uri(HenuApiClient.SchoolOrigin, "/v4/login/cas");
        _handler = handler;
        _fallback = fallback;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<SavedSession> LoginAsync(string username, string password,
        Func<byte[], CancellationToken, Task<string?>>? requestCaptcha = null,
        CancellationToken cancellationToken = default)
    {
        try { return await LoginHttpAsync(username, password, requestCaptcha, cancellationToken); }
        catch (HenuException error) when (error.Kind == ErrorKind.BrowserRequired && _fallback is not null)
        {
            return await _fallback.LoginAsync(_service, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HenuException(ErrorKind.Timeout);
        }
        catch (HttpRequestException) { throw new HenuException(ErrorKind.Network); }
        catch (IOException) { throw new HenuException(ErrorKind.Network); }
    }

    private async Task<SavedSession> LoginHttpAsync(string username, string password,
        Func<byte[], CancellationToken, Task<string?>>? requestCaptcha, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            throw new HenuException(ErrorKind.InvalidConfiguration);

        var cookies = new CookieContainer();
        using var http = new HttpClient(_handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All
        }, disposeHandler: _handler is null)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        var entry = new Uri(_casBase, "login?service=" + Uri.EscapeDataString(_service.AbsoluteUri));
        var login = await FollowAsync(http, cookies, entry, null, cancellationToken);
        if (!SameOrigin(login.Uri, _casBase)) throw new HenuException(ErrorKind.BrowserRequired);

        var (action, fields) = ParseForm(login.Uri, login.Text);
        if (!SameOrigin(action, _casBase) || !action.AbsolutePath.StartsWith(_casBase.AbsolutePath, StringComparison.Ordinal))
            throw new HenuException(ErrorKind.BrowserRequired);
        if (string.IsNullOrEmpty(action.Query) && !string.IsNullOrEmpty(login.Uri.Query))
            action = new UriBuilder(action) { Query = login.Uri.Query.TrimStart('?') }.Uri;
        var salt = fields.GetValueOrDefault("pwdEncryptSalt") ?? "";
        var captchaSwitch = fields.GetValueOrDefault("captchaSwitch") ?? CaptchaMode().Match(login.Text).Groups[1].Value;
        fields.Remove("pwdEncryptSalt");
        fields.Remove("captchaSwitch");
        if (!fields.ContainsKey("execution"))
            throw new HenuException(ErrorKind.BrowserRequired);
        string encrypted;
        try { encrypted = HenuCrypto.EncryptCasPassword(password, salt); }
        catch (ArgumentException) { throw new HenuException(ErrorKind.BrowserRequired); }

        var timestamp = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        var check = await FollowAsync(http, cookies, new Uri(_casBase,
            $"checkNeedCaptcha.htl?username={Uri.EscapeDataString(username.Trim())}&_={timestamp}"),
            null, cancellationToken);
        if (!SameOrigin(check.Uri, _casBase)) throw new HenuException(ErrorKind.BrowserRequired);
        bool needsCaptcha;
        try
        {
            using var json = JsonDocument.Parse(check.Bytes);
            needsCaptcha = json.RootElement.Text("isNeed") switch
            {
                "1" or "true" => true,
                "0" or "false" => false,
                _ => throw new HenuException(ErrorKind.BrowserRequired)
            };
        }
        catch (JsonException) { throw new HenuException(ErrorKind.BrowserRequired); }

        fields["username"] = username.Trim();
        fields["password"] = encrypted;
        if (needsCaptcha)
        {
            if (captchaSwitch == "2") throw new HenuException(ErrorKind.BrowserRequired);
            var image = await FollowAsync(http, cookies, new Uri(_casBase, "getCaptcha.htl?" + timestamp),
                null, cancellationToken);
            if (!SameOrigin(image.Uri, _casBase) || !image.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
                || image.Bytes.Length == 0)
                throw new HenuException(ErrorKind.BrowserRequired);
            if (requestCaptcha is null) throw new HenuException(ErrorKind.CaptchaRequired);
            var answer = await requestCaptcha(image.Bytes, cancellationToken).WaitAsync(cancellationToken);
            fields["captcha"] = string.IsNullOrWhiteSpace(answer)
                ? throw new HenuException(ErrorKind.CaptchaRequired) : answer.Trim();
        }

        var landing = await FollowAsync(http, cookies, action, fields, cancellationToken);
        if (SameOrigin(landing.Uri, _casBase) && landing.Uri.AbsolutePath.StartsWith(_casBase.AbsolutePath, StringComparison.Ordinal))
            throw new HenuException(ErrorKind.PasswordRejected);
        if (!SameOrigin(landing.Uri, _service) || !(landing.Uri.AbsolutePath.StartsWith(_service.AbsolutePath, StringComparison.Ordinal)
            || landing.Uri.AbsolutePath.StartsWith("/h5/", StringComparison.Ordinal)))
            throw new HenuException(ErrorKind.BrowserRequired);

        var (token, userInfo) = ExtractCasCode(landing.Uri) is { } casCode
            ? await ExchangeCasCodeAsync(http, cookies, casCode, cancellationToken)
            : ExtractSession(landing);
        if (string.IsNullOrWhiteSpace(token)) throw new HenuException(ErrorKind.BrowserRequired);
        var saved = cookies.GetAllCookies().Cast<Cookie>().Where(cookie => !cookie.Expired)
            .Select(cookie => new SavedCookie(cookie.Name, cookie.Value, cookie.Domain, cookie.Path,
                cookie.Expires == DateTime.MinValue ? null : new DateTimeOffset(cookie.Expires), cookie.Secure, cookie.HttpOnly))
            .Where(cookie => IsSessionCookie(cookie.Domain, _service, _casBase)).ToList();
        return new(token, saved, userInfo, _clock.GetUtcNow());
    }

    private sealed record Page(Uri Uri, byte[] Bytes, string MediaType)
    {
        public string Text => System.Text.Encoding.UTF8.GetString(Bytes);
    }

    private async Task<Page> FollowAsync(HttpClient http, CookieContainer cookies, Uri uri,
        Dictionary<string, string>? fields, CancellationToken cancellationToken)
    {
        for (var redirects = 0; redirects < 12; redirects++)
        {
            if (!SameOrigin(uri, _casBase) && !SameOrigin(uri, _service))
                throw new HenuException(ErrorKind.BrowserRequired);
            using var request = new HttpRequestMessage(fields is null ? HttpMethod.Get : HttpMethod.Post, uri);
            request.Headers.UserAgent.ParseAdd(HenuApiClient.MobileUserAgent);
            var header = cookies.GetCookieHeader(uri);
            if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);
            if (fields is not null)
            {
                request.Content = new FormUrlEncodedContent(fields);
                request.Headers.TryAddWithoutValidation("Origin", _casBase.GetLeftPart(UriPartial.Authority));
                request.Headers.Referrer = uri;
            }
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var values))
            {
                foreach (var value in values)
                {
                    try { cookies.SetCookies(uri, value); }
                    catch (CookieException) { }
                }
            }

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                if (fields is not null && (int)response.StatusCode is 307 or 308)
                    throw new HenuException(ErrorKind.BrowserRequired);
                uri = new Uri(uri, location);
                fields = null;
                if (SameOrigin(uri, _service) && ExtractCasCode(uri) is not null)
                    return new(uri, [], "");
                continue;
            }
            if (fields is not null && response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new HenuException(ErrorKind.PasswordRejected);
            if (!response.IsSuccessStatusCode) throw new HenuException(ErrorKind.Network);
            return new(uri, await response.Content.ReadAsByteArrayAsync(cancellationToken),
                response.Content.Headers.ContentType?.MediaType ?? "");
        }
        throw new HenuException(ErrorKind.BrowserRequired);
    }

    private static (Uri Action, Dictionary<string, string> Fields) ParseForm(Uri uri, string html)
    {
        foreach (Match form in FormTags().Matches(html))
        {
            var attributes = ReadAttributes(form.Groups[1].Value);
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Match input in InputTags().Matches(form.Groups[2].Value))
            {
                var inputAttributes = ReadAttributes(input.Groups[1].Value);
                var name = inputAttributes.GetValueOrDefault("name");
                var id = inputAttributes.GetValueOrDefault("id");
                var value = inputAttributes.GetValueOrDefault("value") ?? "";
                if (inputAttributes.GetValueOrDefault("type")?.Equals("hidden", StringComparison.OrdinalIgnoreCase) == true
                    && !string.IsNullOrEmpty(name))
                    fields[name] = value;
                if (id is "pwdEncryptSalt" or "captchaSwitch") fields[id] = value;
            }
            if (!fields.ContainsKey("pwdEncryptSalt")) continue;
            var action = attributes.GetValueOrDefault("action");
            if (string.IsNullOrEmpty(action)) return (uri, fields);
            if (Uri.TryCreate(uri, action, out var target)) return (target, fields);
        }
        throw new HenuException(ErrorKind.BrowserRequired);
    }

    private static Dictionary<string, string> ReadAttributes(string tag)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match item in Attributes().Matches(tag))
        {
            var value = item.Groups[2].Success ? item.Groups[2].Value
                : item.Groups[3].Success ? item.Groups[3].Value : item.Groups[4].Value;
            attributes[item.Groups[1].Value] = WebUtility.HtmlDecode(value);
        }
        return attributes;
    }

    private async Task<(string? Token, string? UserInfo)> ExchangeCasCodeAsync(HttpClient http, CookieContainer cookies,
        string casCode, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(_service, "/v4/login/user");
        var h5 = new Uri(_service, "/h5/");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { cas = casCode }), System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.UserAgent.ParseAdd(HenuApiClient.MobileUserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        request.Headers.TryAddWithoutValidation("Origin", _service.GetLeftPart(UriPartial.Authority));
        request.Headers.Referrer = h5;
        var header = cookies.GetCookieHeader(endpoint);
        if (header.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", header);

        using var response = await http.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var value in values)
            {
                try { cookies.SetCookies(endpoint, value); }
                catch (CookieException) { }
            }
        }
        if (!response.IsSuccessStatusCode) throw new HenuException(ErrorKind.BrowserRequired);

        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        try
        {
            using var json = JsonDocument.Parse(bytes);
            var root = json.RootElement;
            if (root.Integer("code") != 0) throw new HenuException(ErrorKind.BrowserRequired);
            var member = root.Get("data").Get("member");
            var token = member.Text("token");
            var userInfo = member.ValueKind == JsonValueKind.Object ? member.GetRawText() : null;
            return (token, userInfo);
        }
        catch (JsonException) { throw new HenuException(ErrorKind.BrowserRequired); }
    }

    private static string? ExtractCasCode(Uri uri)
    {
        var fragment = uri.Fragment;
        var queryPos = fragment.IndexOf('?');
        if (queryPos >= 0 && System.Web.HttpUtility.ParseQueryString(fragment[(queryPos + 1)..])["cas"] is { Length: > 0 } fragCas)
            return fragCas;
        if (!string.IsNullOrEmpty(uri.Query) && System.Web.HttpUtility.ParseQueryString(uri.Query)["cas"] is { Length: > 0 } queryCas)
            return queryCas;
        return null;
    }

    private static (string? Token, string? UserInfo) ExtractSession(Page landing)
    {
        if (landing.MediaType == "application/json")
        {
            try
            {
                using var json = JsonDocument.Parse(landing.Bytes);
                var session = json.RootElement;
                var user = session.Get("UserInfo");
                return (session.Text("token"), user.ValueKind switch
                {
                    JsonValueKind.Undefined or JsonValueKind.Null => null,
                    JsonValueKind.String => user.GetString(),
                    _ => user.GetRawText()
                });
            }
            catch (JsonException) { throw new HenuException(ErrorKind.BrowserRequired); }
        }

        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (Match match in StorageAssignments().Matches(landing.Text))
                entries[match.Groups[1].Value] = Regex.Unescape(
                    match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value);
        }
        catch (ArgumentException) { throw new HenuException(ErrorKind.BrowserRequired); }
        return (entries.GetValueOrDefault("token"), entries.GetValueOrDefault("UserInfo"));
    }

    internal static bool SameOrigin(Uri left, Uri right) => left.Scheme == right.Scheme
        && left.IdnHost == right.IdnHost && left.Port == right.Port;

    internal static bool IsSessionCookie(string value, params Uri[] origins)
    {
        var domain = value.TrimStart('.');
        return domain.Equals("henu.edu.cn", StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith(".henu.edu.cn", StringComparison.OrdinalIgnoreCase)
            || origins.Any(origin => origin.IsLoopback && origin.Host.Equals(domain, StringComparison.OrdinalIgnoreCase));
    }

    [GeneratedRegex("""<form\b((?:"[^"]*"|'[^']*'|[^'">])*)>(.*?)</form\s*>""", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex FormTags();
    [GeneratedRegex("""<input\b((?:"[^"]*"|'[^']*'|[^'">])*)>""", RegexOptions.IgnoreCase)]
    private static partial Regex InputTags();
    [GeneratedRegex("""([\w:-]+)\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>]+))""")]
    private static partial Regex Attributes();
    [GeneratedRegex("""\bsessionStorage\.setItem\(\s*['"](token|UserInfo)['"]\s*,\s*(?:"((?:\\.|[^"\\])*)"|'((?:\\.|[^'\\])*)')\s*\)""")]
    private static partial Regex StorageAssignments();
    [GeneratedRegex("""\bcaptchaSwitch\s*=\s*['"]?([012])\b""")]
    private static partial Regex CaptchaMode();
}
