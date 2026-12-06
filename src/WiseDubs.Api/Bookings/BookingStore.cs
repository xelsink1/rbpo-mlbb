using System.Data;
using Npgsql;

namespace WiseDubs.Api.Bookings;

public sealed class BookingStore
{
    private const string BookingColumns = """
        b.id, b.room_id, r.display_name, r.building,
        b.starts_at, b.ends_at, b.purpose, b.cancelled_at
        """;

    private const string OverlapSql = """
        SELECT count(*) FROM bookings
        WHERE room_id = @room AND cancelled_at IS NULL
          AND id <> @self AND ends_at > @start AND starts_at < @end
        """;

    // Дата начала в Europe/Moscow решает квоту; бронь через полночь относится к дню начала.
    private const string QuotaSql = """
        SELECT count(*) FROM bookings
        WHERE account_id = @account AND cancelled_at IS NULL AND id <> @self
          AND (starts_at AT TIME ZONE 'Europe/Moscow')::date
            = (@start AT TIME ZONE 'Europe/Moscow')::date
        """;

    private const int QuotaLimit = 3;

    private readonly NpgsqlDataSource dataSource;

    public BookingStore(NpgsqlDataSource dataSource) => this.dataSource = dataSource;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var rooms = dataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS rooms (
                id uuid PRIMARY KEY,
                display_name varchar(120) NOT NULL CHECK (btrim(display_name) <> ''),
                building varchar(120) NOT NULL CHECK (btrim(building) <> ''),
                removed boolean NOT NULL DEFAULT false,
                created_at timestamptz NOT NULL
            );
            CREATE INDEX IF NOT EXISTS rooms_catalog ON rooms (removed, id);
            """);
        await rooms.ExecuteNonQueryAsync(cancellationToken);
        await using var bookings = dataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS bookings (
                id uuid PRIMARY KEY,
                account_id uuid NOT NULL,
                room_id uuid NOT NULL,
                starts_at timestamptz NOT NULL,
                ends_at timestamptz NOT NULL,
                purpose varchar(300),
                cancelled_at timestamptz,
                CHECK (starts_at < ends_at)
            );
            CREATE INDEX IF NOT EXISTS bookings_room_interval
                ON bookings (room_id, cancelled_at, starts_at, ends_at);
            CREATE INDEX IF NOT EXISTS bookings_account_start ON bookings (account_id, starts_at);
            """);
        await bookings.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RoomResponse>> ListRoomsAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT id, display_name, building FROM rooms WHERE removed = false ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rooms = new List<RoomResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rooms.Add(new RoomResponse(reader.GetGuid(0), reader.GetString(1), reader.GetString(2)));
        }

        return rooms;
    }

    public async Task<RoomResponse> AddRoomAsync(RoomInput input, CancellationToken cancellationToken)
    {
        var room = new RoomResponse(Guid.NewGuid(), input.DisplayName!, input.Building!);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO rooms (id, display_name, building, removed, created_at)
            VALUES (@id, @name, @building, false, clock_timestamp())
            """);
        command.Parameters.AddWithValue("id", room.Id);
        command.Parameters.AddWithValue("name", room.DisplayName);
        command.Parameters.AddWithValue("building", room.Building);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return room;
    }

    public async Task<RoomAvailabilityResponse?> AvailabilityAsync(Guid roomId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        string name, building;
        await using (var command = new NpgsqlCommand(
            "SELECT display_name, building FROM rooms WHERE id = @id AND removed = false", connection))
        {
            command.Parameters.AddWithValue("id", roomId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            name = reader.GetString(0);
            building = reader.GetString(1);
        }

        var intervals = new List<RoomInterval>();
        await using (var command = new NpgsqlCommand("""
            SELECT starts_at, ends_at FROM bookings
            WHERE room_id = @id AND cancelled_at IS NULL
            ORDER BY starts_at, ends_at
            """, connection))
        {
            command.Parameters.AddWithValue("id", roomId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                intervals.Add(new RoomInterval(reader.GetDateTime(0), reader.GetDateTime(1)));
            }
        }

        return new RoomAvailabilityResponse(roomId, name, building, intervals);
    }

    public async Task<BookingResult> RemoveRoomAsync(Guid roomId, Guid adminId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await SetLockTimeoutAsync(connection, transaction, cancellationToken);
        await LockAccountAsync(connection, transaction, adminId, cancellationToken);
        var room = await LockRoomAsync(connection, transaction, roomId, cancellationToken);
        if (!room.Exists || room.Removed) return new BookingResult(404, Error: "not_found");
        var now = await NowAsync(connection, transaction, cancellationToken);

        var busy = await ScalarCountAsync(connection, transaction, """
            SELECT count(*) FROM bookings
            WHERE room_id = @room AND cancelled_at IS NULL AND ends_at > @now
            """, parameters =>
            {
                parameters.Add(WithValue("room", roomId));
                parameters.Add(WithValue("now", now));
            }, cancellationToken);
        if (busy > 0) return new BookingResult(409, Error: "room_in_use");

        await using (var command = new NpgsqlCommand(
            "UPDATE rooms SET removed = true WHERE id = @id", connection, transaction))
        {
            command.Parameters.AddWithValue("id", roomId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new BookingResult(204);
    }

    public async Task<BookingResult> CreateBookingAsync(Guid userId, BookingInput input,
        CancellationToken cancellationToken)
    {
        var roomId = Guid.Parse(input.RoomId!);
        BookingText.ParseStart(input.StartsAt, out var start);
        var end = start.AddMinutes(input.DurationMinutes!.Value);
        var id = Guid.NewGuid();

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await SetLockTimeoutAsync(connection, transaction, cancellationToken);
        await LockAccountAsync(connection, transaction, userId, cancellationToken);
        var room = await LockRoomAsync(connection, transaction, roomId, cancellationToken);
        if (!room.Exists) return new BookingResult(404, Error: "not_found");
        if (room.Removed) return new BookingResult(409, Error: "room_removed");

        var now = await NowAsync(connection, transaction, cancellationToken);
        if (start <= now) return new BookingResult(409, Error: "past_start");

        var overlaps = await ScalarCountAsync(connection, transaction, OverlapSql, parameters =>
        {
            parameters.Add(WithValue("room", roomId));
            parameters.Add(WithValue("self", id));
            parameters.Add(WithValue("start", start));
            parameters.Add(WithValue("end", end));
        }, cancellationToken);
        if (overlaps > 0) return new BookingResult(409, Error: "interval_conflict");

        var booked = await ScalarCountAsync(connection, transaction, QuotaSql, parameters =>
        {
            parameters.Add(WithValue("account", userId));
            parameters.Add(WithValue("self", id));
            parameters.Add(WithValue("start", start));
        }, cancellationToken);
        if (booked >= QuotaLimit) return new BookingResult(409, Error: "quota_exceeded");

        await using (var command = new NpgsqlCommand("""
            INSERT INTO bookings (id, account_id, room_id, starts_at, ends_at, purpose)
            VALUES (@id, @account, @room, @start, @end, @purpose)
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("account", userId);
            command.Parameters.AddWithValue("room", roomId);
            command.Parameters.AddWithValue("start", start);
            command.Parameters.AddWithValue("end", end);
            command.Parameters.AddWithValue("purpose", (object?)input.Purpose ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new BookingResult(201, new BookingResponse(id, roomId, room.Name, room.Building,
            start, end, input.Purpose, null));
    }

    public async Task<BookingResult> MoveBookingAsync(Guid bookingId, Guid userId, BookingInput input,
        CancellationToken cancellationToken)
    {
        var targetRoomId = input.RoomId is null ? default(Guid?) : Guid.Parse(input.RoomId);
        BookingText.ParseStart(input.StartsAt, out var start);
        var end = start.AddMinutes(input.DurationMinutes!.Value);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await SetLockTimeoutAsync(connection, transaction, cancellationToken);
        await LockAccountAsync(connection, transaction, userId, cancellationToken);
        var snapshot = await ReadBookingAsync(connection, transaction, bookingId, forUpdate: false,
            cancellationToken);
        if (snapshot is null || snapshot.AccountId != userId)
            return new BookingResult(404, Error: "not_found");
        if (snapshot.CancelledAt is not null)
            return new BookingResult(409, Error: "already_cancelled");

        var target = targetRoomId ?? snapshot.RoomId;
        RoomState? targetRoom = null;
        foreach (var roomId in new[] { snapshot.RoomId, target }.Distinct().OrderBy(roomId => roomId))
        {
            var state = await LockRoomAsync(connection, transaction, roomId, cancellationToken);
            if (!state.Exists) return new BookingResult(404, Error: "not_found");
            if (roomId == target) targetRoom = state;
        }

        var booking = await ReadBookingAsync(connection, transaction, bookingId, forUpdate: true,
            cancellationToken);
        if (booking is null || booking.AccountId != userId || booking.RoomId != snapshot.RoomId)
            return new BookingResult(404, Error: "not_found");
        if (booking.CancelledAt is not null)
            return new BookingResult(409, Error: "already_cancelled");
        if (targetRoom is null) return new BookingResult(404, Error: "not_found");
        if (targetRoom.Removed) return new BookingResult(409, Error: "room_removed");
        var now = await NowAsync(connection, transaction, cancellationToken);
        if (now >= booking.StartsAt) return new BookingResult(409, Error: "late_window");
        if (start <= now) return new BookingResult(409, Error: "past_start");

        var overlaps = await ScalarCountAsync(connection, transaction, OverlapSql, parameters =>
        {
            parameters.Add(WithValue("room", target));
            parameters.Add(WithValue("self", bookingId));
            parameters.Add(WithValue("start", start));
            parameters.Add(WithValue("end", end));
        }, cancellationToken);
        if (overlaps > 0) return new BookingResult(409, Error: "interval_conflict");

        var booked = await ScalarCountAsync(connection, transaction, QuotaSql, parameters =>
        {
            parameters.Add(WithValue("account", userId));
            parameters.Add(WithValue("self", bookingId));
            parameters.Add(WithValue("start", start));
        }, cancellationToken);
        if (booked >= QuotaLimit) return new BookingResult(409, Error: "quota_exceeded");

        await using (var command = new NpgsqlCommand("""
            UPDATE bookings SET room_id = @room, starts_at = @start, ends_at = @end,
                purpose = COALESCE(@purpose, purpose)
            WHERE id = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", bookingId);
            command.Parameters.AddWithValue("room", target);
            command.Parameters.AddWithValue("start", start);
            command.Parameters.AddWithValue("end", end);
            command.Parameters.AddWithValue("purpose", (object?)input.Purpose ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new BookingResult(200, new BookingResponse(bookingId, target, targetRoom.Name,
            targetRoom.Building, start, end, input.Purpose ?? booking.Purpose, null));
    }

    public async Task<BookingResult> CancelBookingAsync(Guid bookingId, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await SetLockTimeoutAsync(connection, transaction, cancellationToken);
        await LockAccountAsync(connection, transaction, userId, cancellationToken);
        var snapshot = await ReadBookingAsync(connection, transaction, bookingId, forUpdate: false,
            cancellationToken);
        if (snapshot is null || snapshot.AccountId != userId)
            return new BookingResult(404, Error: "not_found");
        if (snapshot.CancelledAt is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new BookingResult(204);
        }

        var room = await LockRoomAsync(connection, transaction, snapshot.RoomId, cancellationToken);
        if (!room.Exists) return new BookingResult(404, Error: "not_found");
        var booking = await ReadBookingAsync(connection, transaction, bookingId, forUpdate: true,
            cancellationToken);
        if (booking is null || booking.AccountId != userId || booking.RoomId != snapshot.RoomId)
            return new BookingResult(404, Error: "not_found");
        if (booking.CancelledAt is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new BookingResult(204);
        }

        var now = await NowAsync(connection, transaction, cancellationToken);
        if (now >= booking.StartsAt) return new BookingResult(409, Error: "late_window");

        await using (var command = new NpgsqlCommand(
            "UPDATE bookings SET cancelled_at = @now WHERE id = @id", connection, transaction))
        {
            command.Parameters.AddWithValue("id", bookingId);
            command.Parameters.AddWithValue("now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new BookingResult(204);
    }

    public async Task<BookingResponse?> GetBookingAsync(Guid bookingId, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            SELECT {BookingColumns} FROM bookings b
            JOIN rooms r ON r.id = b.room_id
            WHERE b.id = @id AND b.account_id = @user
            """);
        command.Parameters.AddWithValue("id", bookingId);
        command.Parameters.AddWithValue("user", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadBooking(reader) : null;
    }

    public async Task<IReadOnlyList<BookingResponse>> HistoryAsync(Guid userId,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            SELECT {BookingColumns} FROM bookings b
            JOIN rooms r ON r.id = b.room_id
            WHERE b.account_id = @user
            ORDER BY b.starts_at DESC, b.id
            """);
        command.Parameters.AddWithValue("user", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var history = new List<BookingResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            history.Add(ReadBooking(reader));
        }

        return history;
    }

    private static BookingResponse ReadBooking(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.GetDateTime(4), reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetDateTime(7));

    private static async Task SetLockTimeoutAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SET LOCAL lock_timeout = '2s'", connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task LockAccountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid accountId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM accounts WHERE id = @id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("id", accountId);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private async Task<DateTime> NowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT clock_timestamp()", connection, transaction);
        return (DateTime)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<long> ScalarCountAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql, Action<NpgsqlParameterCollection> parameters, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        parameters(command.Parameters);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static NpgsqlParameter WithValue(string name, object value) => new(name, value);

    private sealed record RoomState(bool Exists, bool Removed, string Name, string Building);

    private sealed record BookingRow(Guid AccountId, Guid RoomId, DateTime StartsAt,
        string? Purpose, DateTime? CancelledAt);

    private static async Task<RoomState> LockRoomAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid roomId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT display_name, building, removed FROM rooms WHERE id = @id FOR UPDATE",
            connection, transaction);
        command.Parameters.AddWithValue("id", roomId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new RoomState(false, false, string.Empty, string.Empty);
        }

        return new RoomState(true, reader.GetBoolean(2), reader.GetString(0), reader.GetString(1));
    }

    private static async Task<BookingRow?> ReadBookingAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid bookingId, bool forUpdate, CancellationToken cancellationToken)
    {
        var lockClause = forUpdate ? " FOR UPDATE" : string.Empty;
        await using var command = new NpgsqlCommand($"""
            SELECT account_id, room_id, starts_at, purpose, cancelled_at
            FROM bookings WHERE id = @id{lockClause}
            """, connection, transaction);
        command.Parameters.AddWithValue("id", bookingId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new BookingRow(reader.GetGuid(0), reader.GetGuid(1), reader.GetDateTime(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetDateTime(4));
    }
}
