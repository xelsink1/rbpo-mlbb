using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace WiseDubs.Api.Tests;

public sealed class ListingApp : WebApplicationFactory<Program>
{
    public static readonly Guid Author = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid Recipient = Guid.Parse("22222222-2222-2222-2222-222222222222");
    public static readonly Guid Third = Guid.Parse("33333333-3333-3333-3333-333333333333");
    public static readonly Guid Admin = Guid.Parse("44444444-4444-4444-4444-444444444444");
    public TestLogs Logs { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "Test";
                options.DefaultChallengeScheme = "Test";
            }).AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", _ => { });
            services.AddSingleton<ILoggerProvider>(Logs);
        });
    }

    public HttpClient User(Guid user)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-User", user.ToString());
        return client;
    }

    public async Task<NpgsqlConnection> Database()
    {
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder
        {
            Host = Environment.GetEnvironmentVariable("DB_HOST") ?? "db",
            Database = "wisedubs",
            Username = "wisedubs",
            Password = Environment.GetEnvironmentVariable("DB_PASSWORD")
                ?? throw new InvalidOperationException("DB_PASSWORD is required")
        }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }
}

public sealed class TestAuthentication : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var accounts = new Dictionary<Guid, string>
        {
            [ListingApp.Author] = "Author",
            [ListingApp.Recipient] = "Recipient",
            [ListingApp.Third] = "Third",
            [ListingApp.Admin] = "Administrator"
        };
        if (!Guid.TryParse(Request.Headers["X-Test-User"].ToString(), out var user)
            || !accounts.TryGetValue(user, out var name))
        {
            return Task.FromResult(AuthenticateResult.NoResult());
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.ToString()),
            new(ClaimTypes.Name, name)
        };
        if (user == ListingApp.Admin)
        {
            claims.Add(new Claim(ClaimTypes.Role, "Administrator"));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}

public sealed class TestLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<string> entries = new();

    public int Count => entries.Count;

    public string Since(int offset) => string.Join("\n", entries.ToArray().Skip(offset));

    public ILogger CreateLogger(string categoryName) => new Capture(entries);

    public void Dispose() { }

    private sealed class Capture : ILogger
    {
        private readonly ConcurrentQueue<string> entries;

        public Capture(ConcurrentQueue<string> entries)
        {
            this.entries = entries;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            entries.Enqueue(formatter(state, exception));
            if (exception is not null)
            {
                entries.Enqueue(exception.ToString());
            }
        }
    }
}
