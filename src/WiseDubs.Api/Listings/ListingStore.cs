using System.Data;
using Npgsql;
using NpgsqlTypes;

namespace WiseDubs.Api.Listings;

public sealed class ListingStore
{
    private readonly NpgsqlDataSource dataSource;
    private const string Columns = "id, author_id, title, description, author_contact, meeting_place, state, reservation_id, recipient_id, recipient_name, recipient_contact";

    public ListingStore(NpgsqlDataSource dataSource)
    {
        this.dataSource = dataSource;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var command = dataSource.CreateCommand("""
            CREATE TABLE IF NOT EXISTS listings (
                id uuid PRIMARY KEY,
                author_id uuid NOT NULL,
                title varchar(120) NOT NULL CHECK (btrim(title) <> ''),
                description varchar(4000) NOT NULL CHECK (btrim(description) <> ''),
                author_contact varchar(300) NOT NULL CHECK (btrim(author_contact) <> ''),
                meeting_place varchar(500) NOT NULL CHECK (btrim(meeting_place) <> ''),
                state text NOT NULL CHECK (state IN ('available', 'reserved', 'withdrawn')),
                reservation_id uuid UNIQUE,
                recipient_id uuid,
                recipient_name varchar(120),
                recipient_contact varchar(300),
                CHECK (
                    (state = 'reserved' AND reservation_id IS NOT NULL AND recipient_id IS NOT NULL
                        AND recipient_id <> author_id AND recipient_name IS NOT NULL
                        AND btrim(recipient_name) <> '' AND recipient_contact IS NOT NULL
                        AND btrim(recipient_contact) <> '')
                    OR
                    (state IN ('available', 'withdrawn') AND reservation_id IS NULL
                        AND recipient_id IS NULL AND recipient_name IS NULL AND recipient_contact IS NULL)
                )
            );
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<ListingResponse>> ListAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"SELECT {Columns} FROM listings WHERE state <> 'withdrawn' OR author_id = @user ORDER BY id");
        command.Parameters.AddWithValue("user", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var listings = new List<ListingResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            listings.Add(Read(reader).For(userId));
        }

        return listings;
    }

    public async Task<ListingResponse?> GetAsync(Guid id, Guid userId, bool byReservation,
        CancellationToken cancellationToken)
    {
        var query = byReservation
            ? $"SELECT {Columns} FROM listings WHERE reservation_id = @id AND (author_id = @user OR recipient_id = @user)"
            : $"SELECT {Columns} FROM listings WHERE id = @id AND (state <> 'withdrawn' OR author_id = @user)";
        await using var command = dataSource.CreateCommand(query);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("user", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader).For(userId) : null;
    }

    public async Task<ListingResponse> CreateAsync(ListingInput input, ListingUser user,
        CancellationToken cancellationToken)
    {
        var listing = new Listing(Guid.NewGuid(), user.Id, input.Title!, input.Description!,
            input.AuthorContact!, input.MeetingPlace!, "available", null, null, null, null);
        await using var command = dataSource.CreateCommand("""
            INSERT INTO listings (id, author_id, title, description, author_contact, meeting_place, state)
            VALUES (@id, @author, @title, @description, @authorContact, @meetingPlace, 'available')
            """);
        command.Parameters.AddWithValue("id", listing.Id);
        command.Parameters.AddWithValue("author", user.Id);
        AddContent(command, listing);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return listing.For(user.Id);
    }

    public async Task<ListingResult> ChangeAsync(Guid id, ListingAction action, ListingUser user,
        ListingInput? input, string? contact, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var query = action == ListingAction.Cancel
            ? $"SELECT {Columns} FROM listings WHERE reservation_id = @id FOR UPDATE"
            : $"SELECT {Columns} FROM listings WHERE id = @id FOR UPDATE";
        Listing listing;
        await using (var command = new NpgsqlCommand(query, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return new ListingResult(404);
            }

            listing = Read(reader);
        }

        if (listing.State == "withdrawn" && listing.AuthorId != user.Id)
        {
            return new ListingResult(404);
        }

        switch (action)
        {
            case ListingAction.Edit:
                if (listing.AuthorId != user.Id) return new ListingResult(403);
                if (listing.State != "available") return new ListingResult(409);
                listing = listing with { Title = input!.Title!, Description = input.Description!,
                    AuthorContact = input.AuthorContact!, MeetingPlace = input.MeetingPlace! };
                break;
            case ListingAction.Reserve:
                if (listing.AuthorId == user.Id || listing.State != "available") return new ListingResult(409);
                listing = listing with { State = "reserved", ReservationId = Guid.NewGuid(),
                    RecipientId = user.Id, RecipientName = user.Name, RecipientContact = contact };
                break;
            case ListingAction.Cancel:
                if (listing.RecipientId != user.Id) return new ListingResult(403);
                listing = listing with { State = "available", ReservationId = null,
                    RecipientId = null, RecipientName = null, RecipientContact = null };
                break;
            case ListingAction.Withdraw:
                if (listing.AuthorId != user.Id) return new ListingResult(403);
                if (listing.State == "withdrawn") return new ListingResult(409);
                listing = listing with { State = "withdrawn", ReservationId = null,
                    RecipientId = null, RecipientName = null, RecipientContact = null };
                break;
        }

        await using (var command = new NpgsqlCommand("""
            UPDATE listings SET title = @title, description = @description,
                author_contact = @authorContact, meeting_place = @meetingPlace, state = @state,
                reservation_id = @reservation, recipient_id = @recipient,
                recipient_name = @recipientName, recipient_contact = @recipientContact
            WHERE id = @id
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", listing.Id);
            AddContent(command, listing);
            command.Parameters.AddWithValue("state", listing.State);
            command.Parameters.AddWithValue("reservation", NpgsqlDbType.Uuid, (object?)listing.ReservationId ?? DBNull.Value);
            command.Parameters.AddWithValue("recipient", NpgsqlDbType.Uuid, (object?)listing.RecipientId ?? DBNull.Value);
            command.Parameters.AddWithValue("recipientName", NpgsqlDbType.Text, (object?)listing.RecipientName ?? DBNull.Value);
            command.Parameters.AddWithValue("recipientContact", NpgsqlDbType.Text, (object?)listing.RecipientContact ?? DBNull.Value);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new ListingResult(action == ListingAction.Cancel ? 204 : 200, listing.For(user.Id));
    }

    private static void AddContent(NpgsqlCommand command, Listing listing)
    {
        command.Parameters.AddWithValue("title", listing.Title);
        command.Parameters.AddWithValue("description", listing.Description);
        command.Parameters.AddWithValue("authorContact", listing.AuthorContact);
        command.Parameters.AddWithValue("meetingPlace", listing.MeetingPlace);
    }

    private static Listing Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.GetString(4), reader.GetString(5), reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetGuid(7),
        reader.IsDBNull(8) ? null : reader.GetGuid(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.IsDBNull(10) ? null : reader.GetString(10));
}
