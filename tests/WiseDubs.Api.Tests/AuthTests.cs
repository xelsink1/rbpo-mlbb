using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace WiseDubs.Api.Tests;

[Collection("DatabaseSuite")]
public sealed class AuthTests : IAsyncLifetime, IClassFixture<AuthApp>
{
    private const string Password = "correct-horse-battery";
    private const string Email = "student.one@example.test";

    private readonly AuthApp app;

    public AuthTests(AuthApp database)
    {
        app = database;
    }

    public async Task InitializeAsync()
    {
        using var startup = app.CreateClient();
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand(
            "TRUNCATE sessions, accounts, attempt_events, ip_guard, listings", connection);
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private HttpClient Client() => app.CreateClient();

    private static void Bearer(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

    private static async Task<HttpResponseMessage> Register(HttpClient client, string email,
        string name = "Student One", string password = Password) =>
        await client.PostAsJsonAsync("/api/auth/register",
            new { email, displayName = name, password });

    private static async Task<HttpResponseMessage> Login(HttpClient client, string email,
        string password = Password) =>
        await client.PostAsJsonAsync("/api/auth/login", new { email, password });

    private static async Task<string> AccessToken(HttpResponseMessage login)
    {
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        using var body = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private async Task Execute(string sql)
    {
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T?> Scalar<T>(string sql)
    {
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand(sql, connection);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull or null ? default : (T)result!;
    }

    private async Task InsertEventsAsync(int count, string kind, string? email, bool? ok, string backdate)
    {
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand("""
            INSERT INTO attempt_events (ip, kind, email_norm, password_ok, event_at)
            SELECT (SELECT ip FROM ip_guard LIMIT 1), @kind, @email, @ok,
                clock_timestamp() - @back::interval
            FROM generate_series(1, @count)
            """, connection);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("email", NpgsqlTypes.NpgsqlDbType.Varchar, (object?)email ?? DBNull.Value);
        command.Parameters.AddWithValue("ok", NpgsqlTypes.NpgsqlDbType.Boolean, (object?)ok ?? DBNull.Value);
        command.Parameters.AddWithValue("back", backdate);
        command.Parameters.AddWithValue("count", count);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Guid> CreateAccountAsync()
    {
        using var client = Client();
        using var registered = await Register(client, Email);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        return Guid.Parse((await Body(registered)).GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task GuestIsUnauthorizedWithoutAndWithBrokenTokens()
    {
        using var guest = Client();
        guest.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Basic dXNlcjpwYXNz");
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/listings")).StatusCode);
        guest.DefaultRequestHeaders.Remove("Authorization");

        guest.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer !!!not-a-token!!!");
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/listings")).StatusCode);
        guest.DefaultRequestHeaders.Remove("Authorization");

        guest.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            "Bearer AAABAABAABAABAABAABAABAABAABAABAABAABAABAABA");
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/auth/me")).StatusCode);
        guest.DefaultRequestHeaders.Remove("Authorization");

        guest.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            "Bearer AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task RegistrationStoresHashAndLoginIssuesWorkingSession()
    {
        using var client = Client();
        using var registered = await Register(client, " Student.One@Example.Test ");
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        var account = await Body(registered);
        var id = Guid.Parse(account.GetProperty("id").GetString()!);
        Assert.Equal("Student One", account.GetProperty("displayName").GetString());
        Assert.Equal(Email, account.GetProperty("email").GetString());

        Assert.Equal("User", await Scalar<string>("SELECT role FROM accounts"));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM accounts"));
        var hash = (await Scalar<string>("SELECT password_hash FROM accounts"))!;
        Assert.Equal((byte)1, Convert.FromBase64String(hash)[0]);
        Assert.True(hash.Length > 20);
        Assert.False(hash.Contains(Password, StringComparison.Ordinal));
        Assert.Equal(Email, await Scalar<string>("SELECT email_norm FROM accounts"));

        using var loggedIn = await Login(client, Email);
        var token = await AccessToken(loggedIn);
        Bearer(client, token);
        var me = await Body(await client.GetAsync("/api/auth/me"));
        Assert.Equal(id, me.GetProperty("id").GetGuid());
        Assert.Equal("Student One", me.GetProperty("displayName").GetString());
        Assert.Equal(Email, me.GetProperty("email").GetString());
        Assert.Equal("User", me.GetProperty("role").GetString());

        using var listing = await client.PostAsJsonAsync("/api/listings", new
        {
            title = "Desk lamp",
            description = "A working lamp",
            authorContact = "Contact the author",
            meetingPlace = "Dormitory lobby"
        });
        Assert.Equal(HttpStatusCode.Created, listing.StatusCode);
        Assert.Equal(id, (await Body(listing)).GetProperty("authorId").GetGuid());
    }

    [Theory]
    [InlineData(" student.one@example.test ")]
    [InlineData("STUDENT.ONE@EXAMPLE.TEST")]
    [InlineData("Student.One@Example.Test")]
    public async Task EmailVariantsReferToSameLogin(string variant)
    {
        using var client = Client();
        using var registered = await Register(client, "Student.One@Example.Test");
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        using var loggedIn = await Login(client, variant);
        await AccessToken(loggedIn);
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM accounts"));
    }

    [Fact]
    public async Task DuplicateRegistrationKeepsOriginalAccount()
    {
        using var client = Client();
        using var first = await Register(client, Email);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        foreach (var variant in new[] { Email, "STUDENT.ONE@example.test", $"  {Email}  " })
        {
            using var duplicate = await Register(client, variant, "Other Name", "other-password-9");
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        }

        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM accounts"));
        Assert.Equal("Student One", await Scalar<string>("SELECT display_name FROM accounts"));
        using var oldPassword = await Login(Client(), Email, Password);
        Assert.Equal(HttpStatusCode.OK, oldPassword.StatusCode);
    }

    [Fact]
    public async Task ConcurrentRegistrationsCreateExactlyOneAccount()
    {
        using var first = Client();
        using var second = Client();
        var responses = await Task.WhenAll(
            Register(first, Email, "First Name"),
            Register(second, Email, "Second Name"));
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
            Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM accounts"));
            Assert.Equal(2L, await Scalar<long>(
                "SELECT count(*) FROM attempt_events WHERE kind = 'register' AND password_ok IS NULL"));
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task WrongCredentialsAreDeniedWithoutSessions()
    {
        using var client = Client();
        using var registered = await Register(client, Email);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(client, Email, "wrong-password")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Login(client, "unknown.person@example.test")).StatusCode);
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM sessions"));
        Assert.Equal(2L, await Scalar<long>(
            "SELECT count(*) FROM attempt_events WHERE kind = 'login' AND password_ok = false"));
    }

    [Fact]
    public async Task LogoutStopsOnlyItsOwnSession()
    {
        using var client = Client();
        using var registered = await Register(client, Email);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        var firstToken = await AccessToken(await Login(client, Email));
        var secondToken = await AccessToken(await Login(client, Email));

        using (var first = Client())
        {
            Bearer(first, firstToken);
            Assert.Equal(HttpStatusCode.OK, (await first.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await first.PostAsync("/api/auth/logout", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/auth/me")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await first.PostAsync("/api/auth/logout", null)).StatusCode);
        }

        using (var second = Client())
        {
            Bearer(second, secondToken);
            Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/api/auth/me")).StatusCode);
            Bearer(second, firstToken);
            Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/auth/me")).StatusCode);
        }

        Assert.Equal(2L, await Scalar<long>("SELECT count(*) FROM sessions"));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM sessions WHERE revoked_at IS NULL"));
    }

    [Fact]
    public async Task SessionExpiryIsNotExtendedByRequests()
    {
        using var client = Client();
        using var registered = await Register(client, Email);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        Bearer(client, await AccessToken(await Login(client, Email)));
        var before = await Scalar<DateTime>("SELECT expires_at FROM sessions");
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/me")).StatusCode);
        }

        Assert.Equal(before, await Scalar<DateTime>("SELECT expires_at FROM sessions"));
        await Execute("UPDATE sessions SET expires_at = clock_timestamp() - interval '1 second'");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task TenthPairFailureBlocksEvenCorrectPassword()
    {
        using var creator = Client();
        using var created = await Register(creator, Email);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await InsertEventsAsync(9, "login", Email, false, "1 minute");

        using var first = Client();
        using var second = Client();
        var attempts = await Task.WhenAll(Login(first, Email, "wrong-password"), Login(second, Email, "wrong-2"));
        try
        {
            Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Unauthorized);
            Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        }
        finally
        {
            foreach (var response in attempts) response.Dispose();
        }

        Assert.Equal(10L, await Scalar<long>(
            "SELECT count(*) FROM attempt_events WHERE kind = 'login' AND password_ok = false"));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(Client(), Email)).StatusCode);
    }

    [Fact]
    public async Task HundredthIpLoginPassesThenFurtherOnesFail()
    {
        using var creator = Client();
        using var created = await Register(creator, Email);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await InsertEventsAsync(99, "login", "someone.else@example.test", true, "1 minute");

        using var allowed = Client();
        await AccessToken(await Login(allowed, Email));
        using var blocked = Client();
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(blocked, Email)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await Login(blocked, "another.person@example.test")).StatusCode);
    }

    [Fact]
    public async Task EleventhRegistrationWithinHourIsRejected()
    {
        using var creator = Client();
        using var created = await Register(creator, Email);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await InsertEventsAsync(8, "register", null, null, "1 minute");
        using var tenth = Client();
        using var tenthResponse = await Register(tenth, "tenth.person@example.test");
        Assert.Equal(HttpStatusCode.Created, tenthResponse.StatusCode);
        using var eleventh = Client();
        using var eleventhResponse = await Register(eleventh, "eleventh.person@example.test");
        Assert.Equal(HttpStatusCode.TooManyRequests, eleventhResponse.StatusCode);
        Assert.Equal(0L, await Scalar<long>(
            "SELECT count(*) FROM accounts WHERE email_norm = 'eleventh.person@example.test'"));
    }

    [Fact]
    public async Task CaseVariantDoesNotBypassPairLimit()
    {
        using var creator = Client();
        using var created = await Register(creator, "u@example.test");
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await InsertEventsAsync(9, "login", "u@example.test", false, "1 minute");

        using var variant = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Login(variant, " U@EXAMPLE.TEST ", "wrong-1")).StatusCode);
        Assert.Equal(10L, await Scalar<long>(
            "SELECT count(*) FROM attempt_events WHERE email_norm = 'u@example.test' AND password_ok = false"));
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await Login(variant, "u@example.test", "wrong-2")).StatusCode);
        using var other = Client();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await Login(other, "OTHER.PERSON@example.test", "wrong-3")).StatusCode);
    }

    [Fact]
    public async Task ForwardedHeadersDoNotSpoofIp()
    {
        using var creator = Client();
        using var created = await Register(creator, Email);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var observedIp = await Scalar<string>("SELECT ip FROM ip_guard LIMIT 1");
        Assert.NotNull(observedIp);
        await InsertEventsAsync(10, "login", Email, false, "1 minute");

        using var spoofed = Client();
        spoofed.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.9");
        spoofed.DefaultRequestHeaders.Add("X-Real-IP", "198.51.100.7");
        spoofed.DefaultRequestHeaders.Add("Forwarded", "for=203.0.113.9");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(spoofed, Email)).StatusCode);
    }

    [Fact]
    public async Task OutOfWindowEventsReleaseThePause()
    {
        using var creator = Client();
        using var created = await Register(creator, Email);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await InsertEventsAsync(10, "login", Email, false, "16 minutes");
        Assert.Equal(HttpStatusCode.OK, (await Login(Client(), Email)).StatusCode);

        await Execute("TRUNCATE attempt_events RESTART IDENTITY");
        await InsertEventsAsync(10, "login", Email, false, "14 minutes 50 seconds");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(Client(), Email)).StatusCode);
    }

    [Fact]
    public async Task RestartKeepsAttemptEvents()
    {
        using (var creator = Client())
        {
            using var created = await Register(creator, Email);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        await InsertEventsAsync(10, "login", Email, false, "1 minute");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(Client(), Email)).StatusCode);
        using (var restarted = new AuthApp())
        {
            using var client = restarted.CreateClient();
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(client, Email)).StatusCode);
        }
    }

    [Fact]
    public async Task TechnicalFailureRollsBackWholeFlow()
    {
        await CreateAccountAsync();
        var function = "fail_register_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                RAISE EXCEPTION 'injected-register-failure';
            END;
            $body$;
            CREATE TRIGGER reject_register BEFORE INSERT ON accounts
                FOR EACH ROW EXECUTE FUNCTION {function}();
            """);
        var logSafeEmail = "blocked.person@example.test";
        try
        {
            using var client = Client();
            using var failed = await Register(client, logSafeEmail);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            var error = await failed.Content.ReadAsStringAsync();
            Assert.False(error.Contains("injected-register-failure", StringComparison.Ordinal));
            Assert.Equal(0L, await Scalar<long>(
                "SELECT count(*) FROM accounts WHERE email_norm = 'blocked.person@example.test'"));
            Assert.Equal(0L, await Scalar<long>(
                "SELECT count(*) FROM attempt_events WHERE email_norm = 'blocked.person@example.test'"));
        }
        finally
        {
            await Execute($"DROP TRIGGER reject_register ON accounts; DROP FUNCTION {function}();");
        }

        using var retried = Client();
        using var success = await Register(retried, logSafeEmail);
        Assert.Equal(HttpStatusCode.Created, success.StatusCode);
    }

    [Fact]
    public async Task InvalidInputIsCountedButCreatesNothing()
    {
        using var client = Client();
        using (var emptyName = await client.PostAsJsonAsync("/api/auth/register",
            new { email = Email, displayName = "", password = Password }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, emptyName.StatusCode);
        }

        using (var blankEmail = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "   ", password = Password }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, blankEmail.StatusCode);
        }

        using (var longEmail = await client.PostAsJsonAsync("/api/auth/login",
            new { email = new string('x', 250) + "@example.test", password = Password }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, longEmail.StatusCode);
        }

        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM accounts"));
        Assert.Equal(3L, await Scalar<long>("SELECT count(*) FROM attempt_events"));
    }

    [Fact]
    public async Task TwoUsersCompleteTradeScenario()
    {
        var emails = new[] { "author@example.test", "recipient@example.test", "stranger@example.test" };
        using var client = Client();
        var tokens = new List<string>();
        foreach (var email in emails)
        {
            using var registered = await Register(client, email);
            Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
            tokens.Add(await AccessToken(await Login(client, email)));
        }

        using var author = Client();
        Bearer(author, tokens[0]);
        using var recipient = Client();
        Bearer(recipient, tokens[1]);
        using var stranger = Client();
        Bearer(stranger, tokens[2]);

        using var created = await author.PostAsJsonAsync("/api/listings", new
        {
            title = "Bookshelf",
            description = "Three shelves",
            authorContact = "Room 42",
            meetingPlace = "Lobby"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var listing = await Body(created);
        var listingId = listing.GetProperty("id").GetString()!;

        using var reserved = await recipient.PostAsJsonAsync(
            $"/api/listings/{listingId}/reservations", new { contact = "Knock twice" });
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
        var reservation = await Body(reserved);
        var reservationId = reservation.GetProperty("reservation").GetProperty("id").GetString()!;

        var strangerCard = await Body(await stranger.GetAsync($"/api/listings/{listingId}"));
        Assert.True(!strangerCard.TryGetProperty("reservation", out _)
            || strangerCard.GetProperty("reservation").ValueKind == JsonValueKind.Null);
        Assert.False(strangerCard.GetRawText().Contains("Knock twice", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.Forbidden,
            (await stranger.DeleteAsync($"/api/reservations/{reservationId}")).StatusCode);

        var authorCard = await Body(await author.GetAsync($"/api/listings/{listingId}"));
        Assert.Equal("Knock twice", authorCard.GetProperty("reservation").GetProperty("contact").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await recipient.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await recipient.GetAsync("/api/listings")).StatusCode);
        using var renewed = Client();
        Assert.Equal(HttpStatusCode.OK, (await Login(renewed, emails[1])).StatusCode);
    }
}
