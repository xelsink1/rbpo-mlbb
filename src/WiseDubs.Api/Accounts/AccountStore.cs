using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using Microsoft.Extensions.Identity.Core;
using Npgsql;
using NpgsqlTypes;

namespace WiseDubs.Api.Accounts;

public sealed class AccountStore
{
    private const string Subject = "subject";
    private static readonly TimeSpan LoginWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RegistrationWindow = TimeSpan.FromHours(1);
    private const int PairFailureLimit = 10;
    private const int IpLoginLimit = 100;
    private const int RegistrationLimit = 10;

    private readonly NpgsqlDataSource dataSource;
    private readonly PasswordHasher<object> passwordHasher;

    public AccountStore(NpgsqlDataSource dataSource, PasswordHasher<object> passwordHasher)
    {
        this.dataSource = dataSource;
        this.passwordHasher = passwordHasher;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        foreach (var script in Schema)
        {
            await using var command = dataSource.CreateCommand(script);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<AuthResult> RegisterAsync(string email, string displayName, string password,
        string ip, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        await EnsureIpGuardAsync(connection, transaction, ip, cancellationToken);
        var now = await CurrentTimeAsync(connection, transaction, cancellationToken);
        if (await CountEventsAsync(connection, transaction, ip, "register",
                now - RegistrationWindow, now, cancellationToken) >= RegistrationLimit)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new AuthResult.Limited();
        }

        await transaction.SaveAsync(Subject, cancellationToken);
        try
        {
            var id = Guid.NewGuid();
            var hash = passwordHasher.HashPassword(new object(), password);
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO accounts (id, email_norm, display_name, password_hash, role)
                VALUES (@id, @email, @name, @hash, 'User')
                """, connection, transaction))
            {
                insert.Parameters.AddWithValue("id", id);
                insert.Parameters.AddWithValue("email", NpgsqlDbType.Varchar, email);
                insert.Parameters.AddWithValue("name", NpgsqlDbType.Varchar, displayName);
                insert.Parameters.AddWithValue("hash", NpgsqlDbType.Text, hash);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }

            await InsertEventAsync(connection, transaction, ip, "register", null, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new AuthResult.Registered(id, displayName, email);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(Subject, cancellationToken);
            await InsertEventAsync(connection, transaction, ip, "register", null, null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new AuthResult.Occupied();
        }
    }

    public async Task<AuthResult> LoginAsync(string email, string password, string ip,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        await EnsureIpGuardAsync(connection, transaction, ip, cancellationToken);
        var now = await CurrentTimeAsync(connection, transaction, cancellationToken);
        var from = now - LoginWindow;
        var pairFailures = await CountPairFailuresAsync(connection, transaction, ip, email, from, now,
            cancellationToken);
        if (pairFailures < PairFailureLimit
            && await CountEventsAsync(connection, transaction, ip, "login", from, now, cancellationToken) < IpLoginLimit)
        {
            await transaction.SaveAsync(Subject, cancellationToken);
            try
            {
                string? storedHash = null;
                Guid accountId = Guid.Empty;
                await using (var select = new NpgsqlCommand(
                    "SELECT id, password_hash FROM accounts WHERE email_norm = @email",
                    connection, transaction))
                {
                    select.Parameters.AddWithValue("email", NpgsqlDbType.Varchar, email);
                    await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                    if (await reader.ReadAsync(cancellationToken))
                    {
                        accountId = reader.GetGuid(0);
                        storedHash = reader.GetString(1);
                    }
                }

                if (storedHash is not null
                    && passwordHasher.VerifyHashedPassword(new object(), storedHash, password)
                        != PasswordVerificationResult.Failed)
                {
                    var token = RandomNumberGenerator.GetBytes(32);
                    await using (var insert = new NpgsqlCommand("""
                        INSERT INTO sessions (token_hash, account_id, issued_at, expires_at)
                        VALUES (@hash, @account, clock_timestamp(), clock_timestamp() + interval '7 days')
                        """, connection, transaction))
                    {
                        insert.Parameters.Add(new("hash", NpgsqlDbType.Bytea) { Value = Tokens.Hash(token) });
                        insert.Parameters.AddWithValue("account", accountId);
                        await insert.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await InsertEventAsync(connection, transaction, ip, "login", email, true, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new AuthResult.LoggedIn(Base64Url.EncodeToString(token));
                }

                await transaction.RollbackAsync(Subject, cancellationToken);
                await InsertEventAsync(connection, transaction, ip, "login", email, false, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new AuthResult.Denied();
            }
        }

        await transaction.RollbackAsync(cancellationToken);
        return new AuthResult.Limited();
    }

    public async Task<bool> RevokeAsync(byte[] tokenHash, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE sessions SET revoked_at = clock_timestamp()
            WHERE token_hash = @hash AND revoked_at IS NULL AND expires_at > clock_timestamp()
            """);
        command.Parameters.Add(new("hash", NpgsqlDbType.Bytea) { Value = tokenHash });
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<AccountRow?> AuthenticateAsync(byte[] tokenHash, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT a.id, a.display_name, a.email_norm, a.role
            FROM sessions s JOIN accounts a ON a.id = s.account_id
            WHERE s.token_hash = @hash AND s.revoked_at IS NULL AND s.expires_at > clock_timestamp()
            """);
        command.Parameters.Add(new("hash", NpgsqlDbType.Bytea) { Value = tokenHash });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AccountRow(reader.GetGuid(0), reader.GetString(2), reader.GetString(1), reader.GetString(3));
    }

    public async Task<AccountRow?> GetCurrentAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, display_name, email_norm, role FROM accounts WHERE id = @id");
        command.Parameters.AddWithValue("id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new AccountRow(reader.GetGuid(0), reader.GetString(2), reader.GetString(1), reader.GetString(3));
    }

    public async Task<bool> RecordInvalidAsync(string kind, string? email, string ip,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        await EnsureIpGuardAsync(connection, transaction, ip, cancellationToken);
        var now = await CurrentTimeAsync(connection, transaction, cancellationToken);
        var from = now - Window(kind);
        var total = await CountEventsAsync(connection, transaction, ip, kind, from, now, cancellationToken);
        var blocked = total >= Limit(kind)
            || (kind == "login" && email is not null
                && await CountPairFailuresAsync(connection, transaction, ip, email, from, now, cancellationToken)
                    >= PairFailureLimit);
        if (blocked)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await InsertEventAsync(connection, transaction, ip, kind, email, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static readonly string[] Schema =
    [
        """
        CREATE TABLE IF NOT EXISTS accounts (
            id uuid PRIMARY KEY,
            email_norm varchar(200) NOT NULL CHECK (btrim(email_norm) <> ''),
            display_name varchar(120) NOT NULL CHECK (btrim(display_name) <> ''),
            password_hash text NOT NULL,
            role text NOT NULL CHECK (role IN ('User', 'Administrator')),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        )
        """,
        "CREATE UNIQUE INDEX IF NOT EXISTS accounts_email_norm_unique ON accounts (email_norm)",
        """
        CREATE TABLE IF NOT EXISTS sessions (
            token_hash bytea PRIMARY KEY,
            account_id uuid NOT NULL REFERENCES accounts (id),
            issued_at timestamptz NOT NULL,
            expires_at timestamptz NOT NULL,
            revoked_at timestamptz
        )
        """,
        "CREATE INDEX IF NOT EXISTS sessions_account_id ON sessions (account_id)",
        "CREATE TABLE IF NOT EXISTS ip_guard (ip text PRIMARY KEY)",
        """
        CREATE TABLE IF NOT EXISTS attempt_events (
            event_id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            ip text NOT NULL,
            kind text NOT NULL CHECK (kind IN ('login', 'register')),
            email_norm varchar(200),
            password_ok boolean,
            event_at timestamptz NOT NULL
        )
        """,
        "CREATE INDEX IF NOT EXISTS attempt_events_ip_kind_time ON attempt_events (ip, kind, event_at)"
    ];

    private static TimeSpan Window(string kind) =>
        kind == "login" ? LoginWindow : RegistrationWindow;

    private static int Limit(string kind) =>
        kind == "login" ? IpLoginLimit : RegistrationLimit;

    private static async Task EnsureIpGuardAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string ip, CancellationToken cancellationToken)
    {
        await using (var ensure = new NpgsqlCommand(
            "INSERT INTO ip_guard (ip) VALUES (@ip) ON CONFLICT DO NOTHING", connection, transaction))
        {
            ensure.Parameters.AddWithValue("ip", NpgsqlDbType.Text, ip);
            await ensure.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var coordination = new NpgsqlCommand(
            "SELECT ip FROM ip_guard WHERE ip = @ip FOR UPDATE", connection, transaction);
        coordination.Parameters.AddWithValue("ip", NpgsqlDbType.Text, ip);
        await coordination.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<DateTime> CurrentTimeAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection, transaction);
        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<int> CountEventsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string ip, string kind, DateTime from, DateTime to, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM attempt_events
            WHERE ip = @ip AND kind = @kind AND event_at > @from AND event_at <= @to
            """, connection, transaction);
        command.Parameters.AddWithValue("ip", NpgsqlDbType.Text, ip);
        command.Parameters.AddWithValue("kind", NpgsqlDbType.Text, kind);
        command.Parameters.Add(new("from", NpgsqlDbType.TimestampTz) { Value = from });
        command.Parameters.Add(new("to", NpgsqlDbType.TimestampTz) { Value = to });
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<int> CountPairFailuresAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string ip, string email, DateTime from, DateTime to,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*) FROM attempt_events
            WHERE ip = @ip AND kind = 'login' AND email_norm = @email AND password_ok = false
                AND event_at > @from AND event_at <= @to
            """, connection, transaction);
        command.Parameters.AddWithValue("ip", NpgsqlDbType.Text, ip);
        command.Parameters.AddWithValue("email", NpgsqlDbType.Varchar, email);
        command.Parameters.Add(new("from", NpgsqlDbType.TimestampTz) { Value = from });
        command.Parameters.Add(new("to", NpgsqlDbType.TimestampTz) { Value = to });
        return (int)(long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task InsertEventAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string ip, string kind, string? email, bool? passwordOk, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO attempt_events (ip, kind, email_norm, password_ok, event_at)
            VALUES (@ip, @kind, @email, @passwordOk, clock_timestamp())
            """, connection, transaction);
        command.Parameters.AddWithValue("ip", NpgsqlDbType.Text, ip);
        command.Parameters.AddWithValue("kind", NpgsqlDbType.Text, kind);
        command.Parameters.Add(new("email", NpgsqlDbType.Varchar) { Value = (object?)email ?? DBNull.Value });
        command.Parameters.Add(new("passwordOk", NpgsqlDbType.Boolean) { Value = (object?)passwordOk ?? DBNull.Value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
