using System.Net;
using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private const string TestUsername = "fixture@xmu.edu.my";
    private const string TestPassword = "Test-密+ &%:pw";
    private const string LoginToken = "fake-token-for-this-session";
    private const string LoginFixture = """
        <!doctype html><html><body id="page-login-index">
        <form class="login-form" action="https://l.xmu.edu.my/login/index.php" method="post" id="login">
          <input type="hidden" name="logintoken" value="fake-token-for-this-session">
          <input type="text" name="username" id="username" autocomplete="username">
          <input type="password" name="password" id="password" autocomplete="current-password">
          <button type="submit" id="loginbtn">Log in</button>
        </form></body></html>
        """;

    private static Task AccountVaultLifecycle()
    {
        string path = TempPath();
        try
        {
            var vault = new AccountStore(path);
            Equal(SessionLoadStatus.Missing, vault.Load().Status);
            var first = vault.Add(TestUsername, TestPassword);
            var second = vault.Add("second@example.test", "Other-password");
            var reopened = new AccountStore(path);
            Equal(first, reopened.Load().DefaultAccount);
            Equal(TestPassword, reopened.ReadDefaultPassword(first));
            Equal<string?>(null, reopened.ReadDefaultPassword(second));
            Expect(reopened.SaveDefaultSession(first, [Cookie]), "The default session should be saved.");
            Equal(Cookie, reopened.ReadDefaultSession(first).Single());

            reopened.SetDefault(second);
            Equal(0, reopened.ReadDefaultSession(second).Count);
            Equal(0, reopened.ReadDefaultSession(first).Count);
            Expect(!reopened.SaveDefaultSession(first, [Cookie]), "An inactive account must not accept a session write.");
            reopened.SetDefault(first);
            Equal(Cookie, reopened.ReadDefaultSession(first).Single());
            Equal(first, reopened.Update(first, first.Username, null));
            Equal(Cookie, reopened.ReadDefaultSession(first).Single());

            var replacement = reopened.Update(first, "changed@example.test", "new-fixture-pass");
            Equal(first.Id, replacement.Id);
            Expect(first.Revision != replacement.Revision, "Credential edits should invalidate outstanding work.");
            Equal(replacement, reopened.Load().DefaultAccount);
            Equal("new-fixture-pass", reopened.ReadDefaultPassword(replacement));
            Equal(0, reopened.ReadDefaultSession(replacement).Count);
            Expect(!reopened.SaveDefaultSession(first, [Cookie]), "A stale account revision must not be written back.");

            byte[] vaultBytes = File.ReadAllBytes(path);
            foreach (string secret in new[] { TestUsername, TestPassword, "new-fixture-pass", FakeSecret })
                Expect(vaultBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)) < 0, "The vault contains plaintext account data.");

            Expect(reopened.SaveDefaultSession(replacement, [Cookie]), "Replacement should accept its own session.");
            reopened.Delete(replacement);
            Equal<SavedMoodleAccount?>(null, reopened.Load().DefaultAccount);
            Equal(second, reopened.Load().Accounts.Single());
            Equal<string?>(null, reopened.ReadDefaultPassword(replacement));
            Equal(0, reopened.ReadDefaultSession(replacement).Count);
            Expect(!reopened.SaveDefaultSession(replacement, [Cookie]), "Deletion must invalidate outstanding work.");
            reopened.SetDefault(second);
            reopened.SetDefault(null);
            Equal<SavedMoodleAccount?>(null, reopened.Load().DefaultAccount);
            reopened.Delete(second);
            Equal(SessionLoadStatus.Loaded, reopened.Load().Status);
            Equal(0, reopened.Load().Accounts.Count);
            return Task.CompletedTask;
        }
        finally { File.Delete(path); }
    }

    private static Task AccountVaultSetupCredentials()
    {
        string path = TempPath();
        try
        {
            var vault = new AccountStore(path);
            var first = vault.SaveSetupCredentials(null, TestUsername, TestPassword);
            Equal(first, vault.Load().DefaultAccount);
            Expect(vault.SaveDefaultSession(first, [Cookie]), "The fixture must have a cached session before editing.");
            ExpectThrows<InvalidOperationException>(() => vault.SaveSetupCredentials(null, "second@example.test", "new"));
            var otherProcess = new AccountStore(path);
            var second = otherProcess.Add("second@example.test", "second");
            otherProcess.SetDefault(second);
            ExpectThrows<InvalidOperationException>(() => vault.SaveSetupCredentials(first, first.Username, "stale-edit"));
            Equal(second, vault.Load().DefaultAccount);
            otherProcess.SetDefault(first);
            var replacement = vault.SaveSetupCredentials(first, "ignored-rename", "corrected");
            Equal(first.Username, replacement.Username);
            Equal(0, vault.ReadDefaultSession(replacement).Count);
            Equal("corrected", vault.ReadDefaultPassword(replacement));
            ExpectThrows<InvalidOperationException>(() => vault.SaveSetupCredentials(first, first.Username, "old-revision"));
            return Task.CompletedTask;
        }
        finally { File.Delete(path); }
    }

    private static Task AccountVaultFailures()
    {
        string path = TempPath();
        try
        {
            var vault = new AccountStore(path);
            var first = vault.Add(TestUsername, TestPassword);
            ExpectThrows<ArgumentException>(() => vault.Add(TestUsername.ToUpperInvariant(), "different"));
            ExpectThrows<ArgumentException>(() => vault.Update(first, "other-user", null));
            var updated = vault.Update(first, first.Username, "changed");
            ExpectThrows<InvalidOperationException>(() => vault.Delete(first));
            Equal(updated, vault.Load().DefaultAccount);
            Equal("changed", vault.ReadDefaultPassword(updated));

            byte[] bad = [88, 55, 33];
            File.WriteAllBytes(path, bad);
            Equal(SessionLoadStatus.Invalid, vault.Load().Status);
            ExpectThrows<InvalidOperationException>(() => vault.Add(TestUsername, TestPassword));
            Expect(File.ReadAllBytes(path).SequenceEqual(bad), "A corrupt vault should not be overwritten by account editing.");
            return Task.CompletedTask;
        }
        finally { File.Delete(path); }
    }

    private static async Task ReopenAccountVaultInNewProcess()
    {
        string path = TempPath();
        try
        {
            var vault = new AccountStore(path);
            SavedMoodleAccount account = vault.Add(TestUsername, TestPassword);
            Expect(vault.SaveDefaultSession(account, [Cookie]), "The account should accept a session before restart.");
            await VerifyStorageInChild("--reopen-test-accounts", path, "saved-account=ok");
        }
        finally { File.Delete(path); }
    }

    private static async Task DefaultLoginHandshake()
    {
        int requests = 0;
        CookieContainer? loginJar = null;
        var client = Client(async (jar, request, token) =>
        {
            var uri = request.RequestUri!;
            Equal(MoodleClient.Origin.Authority, uri.Authority);
            switch (++requests)
            {
                case 1:
                    Equal(HttpMethod.Get, request.Method);
                    Equal("/login/index.php", uri.PathAndQuery);
                    Equal(0, jar.GetCookies(uri).Count);
                    loginJar = jar;
                    SetFixtureCookie(jar, "pre-login");
                    return Html(LoginFixture);
                case 2:
                    Equal(HttpMethod.Post, request.Method);
                    Equal("/login/index.php", uri.PathAndQuery);
                    Equal("pre-login", jar.GetCookies(uri)["MoodleSession"]?.Value);
                    Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.MediaType);
                    var fields = (await request.Content.ReadAsStringAsync(token)).Split('&')
                        .Select(field => field.Split('=', 2)).ToDictionary(pair => pair[0], pair => WebUtility.UrlDecode(pair[1]));
                    Equal(3, fields.Count);
                    Equal(TestUsername, fields["username"]);
                    Equal(TestPassword, fields["password"]);
                    Equal(LoginToken, fields["logintoken"]);
                    SetFixtureCookie(jar, FakeSecret);
                    return LoginRedirect("/login/index.php?testsession=42");
                case 3:
                    Equal(HttpMethod.Get, request.Method);
                    Equal("/login/index.php?testsession=42", uri.PathAndQuery);
                    Equal(FakeSecret, jar.GetCookies(uri)["MoodleSession"]?.Value);
                    return LoginRedirect("/my/");
                case 4:
                    Expect(!ReferenceEquals(loginJar, jar), "Course validation should use a separate HTTP client and only the extracted session.");
                    Equal(HttpMethod.Get, request.Method);
                    Equal("/my/courses.php", uri.AbsolutePath);
                    Equal(FakeSecret, jar.GetCookies(uri)["MoodleSession"]?.Value);
                    return Html(CoursesPage);
                case 5:
                    Equal("/lib/ajax/service.php", uri.AbsolutePath);
                    var course = new CourseSample(426, "Default account fixture");
                    return CoursePage(1, course);
                case 6:
                    Equal("/lib/ajax/service.php", uri.AbsolutePath);
                    return CoursePage(1);
                default:
                    throw new InvalidOperationException("Unexpected duplicate login or course request.");
            }
        });

        var result = await client.SignInAsync(TestUsername, TestPassword);
        Equal(MoodleSignInStatus.Success, result.Status);
        Equal(426L, result.Courses!.Courses.Single().Id);
        Equal(FakeSecret, result.Courses.UpdatedCookies!.Single().Value);
        Equal(6, requests);
    }

    private static async Task DefaultLoginRefusesUnexpectedForm()
    {
        string[] pages = [
            LoginFixture.Replace("https://l.xmu.edu.my/login/index.php", "https://example.test/login/index.php"),
            LoginFixture.Replace("https://l.xmu.edu.my/login/index.php", "https://l.xmu.edu.my:444/login/index.php"),
            LoginFixture.Replace("method=\"post\"", "method=\"get\""),
            LoginFixture.Replace("name=\"logintoken\"", "name=\"another\""),
            LoginFixture.Replace("id=\"loginbtn\"", "id=\"loginbtn\" formaction=\"https://example.test/\""),
            LoginFixture.Replace("</form>", "<input name=\"otp\"></form>"),
            LoginFixture.Replace("</form>", "<div class=\"g-recaptcha\"></div></form>"),
            LoginFixture.Replace("</form>", "<input type=\"hidden\" name=\"logintoken\" value=\"duplicate\"></form>"),
            $"<html><!-- {LoginFixture} --></html>",
            $"<html><script type=\"text/template\">{LoginFixture}</script></html>"
        ];
        foreach (string page in pages)
        {
            int calls = 0;
            var client = Client((jar, request, _) =>
            {
                Equal(HttpMethod.Get, request.Method);
                calls++;
                SetFixtureCookie(jar, "pre-login");
                return Task.FromResult(Html(page));
            });
            Equal(MoodleSignInStatus.ManualRequired, (await client.SignInAsync(TestUsername, TestPassword)).Status);
            Equal(1, calls);
        }
    }

    private static async Task DefaultLoginDoesNotRetry()
    {
        (Func<HttpResponseMessage> submit, MoodleSignInStatus expect)[] cases = [
            (() => LoginRedirect("https://cas.xmu.edu.my/cas/login"), MoodleSignInStatus.ManualRequired),
            (() => LoginRedirect("/login/index.php?loginredirect=1"), MoodleSignInStatus.ManualRequired),
            (() => LoginRedirect("/login/index.php?testsession=42", HttpStatusCode.TemporaryRedirect), MoodleSignInStatus.ManualRequired),
            (() => Html(LoginFixture), MoodleSignInStatus.ManualRequired),
            (() => new(HttpStatusCode.ServiceUnavailable), MoodleSignInStatus.NetworkError),
            (() => throw new HttpRequestException("synthetic network fault"), MoodleSignInStatus.NetworkError)
        ];
        foreach (var (submit, expect) in cases)
        {
            int calls = 0;
            var client = Client((jar, request, _) =>
            {
                if (++calls == 1)
                {
                    Equal(HttpMethod.Get, request.Method);
                    SetFixtureCookie(jar, "pre-login");
                    return Task.FromResult(Html(LoginFixture));
                }
                Equal(2, calls);
                Equal(HttpMethod.Post, request.Method);
                return Task.FromResult(submit());
            });
            Equal(expect, (await client.SignInAsync(TestUsername, TestPassword)).Status);
            Equal(2, calls);
        }
    }

    private static void ExpectThrows<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static HttpResponseMessage LoginRedirect(string target, HttpStatusCode status = HttpStatusCode.SeeOther) =>
        new(status) { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } };

    private static void SetFixtureCookie(CookieContainer jar, string value) =>
        jar.Add(MoodleClient.Origin, new Cookie("MoodleSession", value, "/") { Secure = true, HttpOnly = true });
}
