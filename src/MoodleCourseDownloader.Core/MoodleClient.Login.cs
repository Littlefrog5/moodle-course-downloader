using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace MoodleCourseDownloader.Core;

public enum MoodleSignInStatus { Success, ManualRequired, NetworkError, PermissionDenied, UnexpectedResponse }

public sealed record MoodleSignInResult(MoodleSignInStatus Status, MoodleProbeResult? Courses = null);

public sealed partial class MoodleClient
{
    private static Uri LoginUri => new(Origin, "/login/index.php");
    private static readonly Regex LoginMarkup = new(
        """<!--[\s\S]*?(?:-->|\z)|<(?<raw>script|style|title|textarea|iframe|xmp|noscript|template)(?=[\s/>])(?:[^"'<>]|"[^"]*"|'[^']*')*>[\s\S]*?(?:</\k<raw>\s*>|\z)|<(?<close>/)?(?<tag>[a-z][a-z0-9:-]*)(?=[\s/>])(?<attributes>(?:[^"'<>]|"[^"]*"|'[^']*')*)>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex LoginAttributes = new(
        """\G\s+(?<name>[^\s"'<>/=`]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'<>`=]+)))?""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public async Task<MoodleSignInResult> SignInAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!AccountStore.IsValidUsername(username) || !AccountStore.IsValidPassword(password))
            return new(MoodleSignInStatus.ManualRequired);

        IReadOnlyList<MoodleCookie> cookies;
        try
        {
            var jar = new CookieContainer(256, MaxInputCookies, 8192);
            var paths = new HashSet<string>(StringComparer.Ordinal) { "/", "/my/courses.php", "/lib/ajax/service.php" };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ProbeTimeout);
            using var client = new HttpClient(_handlerFactory(jar)) { Timeout = Timeout.InfiniteTimeSpan };

            string loginToken;
            using (var page = await client.GetAsync(LoginUri, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                       .ConfigureAwait(false))
            {
                if (ClassifyHttpStatus(page.StatusCode) == ProbeStatus.NetworkError)
                    return new(MoodleSignInStatus.NetworkError);
                if (page.StatusCode != HttpStatusCode.OK ||
                    !string.Equals(page.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                    return new(MoodleSignInStatus.ManualRequired);

                string html = await ReadBoundedTextAsync(page.Content, MaxPageBytes, timeout.Token).ConfigureAwait(false);
                if (!TryReadLoginToken(html, out loginToken) ||
                    !jar.GetCookies(LoginUri).Any(cookie => cookie.Name.StartsWith("MoodleSession", StringComparison.Ordinal)))
                    return new(MoodleSignInStatus.ManualRequired);
            }

            // The target is fixed independently of the HTML. Never follow a credential POST redirect as a POST.
            using var submit = new HttpRequestMessage(HttpMethod.Post, LoginUri)
            {
                Content = new FormUrlEncodedContent([
                    new("logintoken", loginToken), new("username", username), new("password", password)
                ])
            };
            submit.Headers.Referrer = LoginUri;
            submit.Headers.TryAddWithoutValidation("Origin", Origin.GetLeftPart(UriPartial.Authority));
            using var submitted = await client.SendAsync(submit, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            RememberCookiePaths(paths, submitted, LoginUri);
            if (ClassifyHttpStatus(submitted.StatusCode) == ProbeStatus.NetworkError)
                return new(MoodleSignInStatus.NetworkError);
            if (!TryReadLoginRedirect(submitted, out Uri? next))
                return new(MoodleSignInStatus.ManualRequired);

            if (next.AbsolutePath == LoginUri.AbsolutePath && IsSessionConfirmation(next.Query))
            {
                using var confirmed = await client.GetAsync(next, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                RememberCookiePaths(paths, confirmed, next);
                if (ClassifyHttpStatus(confirmed.StatusCode) == ProbeStatus.NetworkError)
                    return new(MoodleSignInStatus.NetworkError);
                if (!TryReadLoginRedirect(confirmed, out next))
                    return new(MoodleSignInStatus.ManualRequired);
            }

            if (next.AbsolutePath is not ("/" or "/index.php" or "/my" or "/my/" or "/my/index.php" or "/my/courses.php"))
                return new(MoodleSignInStatus.ManualRequired);

            cookies = CollectSessionCookies(jar, paths);
            if (cookies.Count == 0)
                return new(MoodleSignInStatus.ManualRequired);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or SocketException or TimeoutException)
        {
            return new(MoodleSignInStatus.NetworkError);
        }
        catch (Exception ex) when (ex is ResponseLimitExceededException or CookieException or RegexMatchTimeoutException)
        {
            return new(MoodleSignInStatus.ManualRequired);
        }

        MoodleProbeResult courses = await ListCoursesAsync(cookies, cancellationToken).ConfigureAwait(false);
        return courses.Status switch
        {
            ProbeStatus.Success or ProbeStatus.NoCourses when courses.UpdatedCookies is { Count: > 0 } =>
                new(MoodleSignInStatus.Success, courses),
            ProbeStatus.Success or ProbeStatus.NoCourses => new(MoodleSignInStatus.ManualRequired),
            ProbeStatus.AuthenticationRequired => new(MoodleSignInStatus.ManualRequired, courses),
            ProbeStatus.PermissionDenied => new(MoodleSignInStatus.PermissionDenied, courses),
            ProbeStatus.NetworkError => new(MoodleSignInStatus.NetworkError, courses),
            _ => new(MoodleSignInStatus.UnexpectedResponse, courses)
        };
    }

    private static bool TryReadLoginRedirect(HttpResponseMessage response,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? target)
    {
        target = null;
        return response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther &&
               response.Headers.Location is { } location &&
               Uri.TryCreate(LoginUri, location, out target) && IsSameOrigin(target);
    }

    private static bool IsSessionConfirmation(string query) =>
        query.StartsWith("?testsession=", StringComparison.Ordinal) && query.Length is > 13 and <= 33 &&
        query[13..].All(char.IsAsciiDigit);

    private static bool TryReadLoginToken(string html, out string token)
    {
        token = string.Empty;
        bool inForm = false;
        bool inLoginForm = false;
        bool foundLoginForm = false;
        bool foundUsername = false;
        bool foundPassword = false;
        foreach (Match element in LoginMarkup.Matches(html))
        {
            string tag = element.Groups["tag"].Value.ToLowerInvariant();
            string rawTag = element.Groups["raw"].Value;
            if (inLoginForm && rawTag.Equals("textarea", StringComparison.OrdinalIgnoreCase))
                return false;
            bool closing = element.Groups["close"].Success;
            if (tag == "form" && closing)
            {
                if (inLoginForm && (token.Length == 0 || !foundUsername || !foundPassword))
                    return false;
                inForm = inLoginForm = false;
                continue;
            }

            if (closing || (tag != "form" && tag != "base" && !inLoginForm))
                continue;
            if (inLoginForm && (tag is "select" or "fieldset" || HasLoginChallengeMarker(element.Value)))
                return false;
            if (tag is not ("form" or "input" or "button" or "base"))
                continue;

            if (!TryReadLoginAttributes(element.Groups["attributes"].Value, out var fields))
                return false;
            if (tag == "base" && fields.ContainsKey("href"))
                return false;

            if (tag == "form")
            {
                if (fields.GetValueOrDefault("id") != "login")
                {
                    if (inLoginForm)
                        return false;
                    inForm = true;
                    continue;
                }

                if (inForm || foundLoginForm ||
                    !string.Equals(fields.GetValueOrDefault("method"), "post", StringComparison.OrdinalIgnoreCase) ||
                    !Uri.TryCreate(LoginUri, fields.GetValueOrDefault("action"), out Uri? action) ||
                    action != LoginUri || action.UserInfo.Length != 0 || action.Fragment.Length != 0 ||
                    (fields.TryGetValue("enctype", out string? encoding) && encoding != "application/x-www-form-urlencoded"))
                    return false;

                foundLoginForm = inLoginForm = inForm = true;
                continue;
            }

            if (fields.ContainsKey("formaction") || fields.ContainsKey("formmethod") ||
                fields.ContainsKey("formenctype") || fields.ContainsKey("form"))
                return false;
            if (!fields.TryGetValue("name", out string? name) || name.Length == 0)
                continue;
            if (tag != "input" || fields.ContainsKey("disabled") || fields.ContainsKey("readonly"))
                return false;

            string type = fields.GetValueOrDefault("type", "text").ToLowerInvariant();
            switch (name)
            {
                case "username" when !foundUsername && type is "text" or "email":
                    foundUsername = true;
                    break;
                case "password" when !foundPassword && type == "password":
                    foundPassword = true;
                    break;
                case "logintoken" when token.Length == 0 && type == "hidden":
                    token = fields.GetValueOrDefault("value", string.Empty);
                    if (token.Length is 0 or > 512 || token.Any(char.IsControl))
                        return false;
                    break;
                default:
                    return false;
            }
        }

        return foundLoginForm && !inLoginForm && token.Length > 0 && foundUsername && foundPassword;
    }

    private static bool TryReadLoginAttributes(string attributes, out Dictionary<string, string> fields)
    {
        fields = new(StringComparer.OrdinalIgnoreCase);
        int consumed = 0;
        foreach (Match field in LoginAttributes.Matches(attributes))
        {
            consumed = field.Index + field.Length;
            if (!fields.TryAdd(field.Groups["name"].Value, WebUtility.HtmlDecode(field.Groups["value"].Value)))
                return false;
        }
        return attributes[consumed..].Trim() is "" or "/";
    }

    private static bool HasLoginChallengeMarker(string markup) =>
        markup.Contains("recaptcha", StringComparison.OrdinalIgnoreCase) ||
        markup.Contains("hcaptcha", StringComparison.OrdinalIgnoreCase) ||
        markup.Contains("cf-turnstile", StringComparison.OrdinalIgnoreCase);
}
