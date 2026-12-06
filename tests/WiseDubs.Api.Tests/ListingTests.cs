using System.Net;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace WiseDubs.Api.Tests;

[Collection("DatabaseSuite")]
public sealed class ListingTests : IClassFixture<ListingApp>
{
    private readonly ListingApp app;

    public ListingTests(ListingApp app)
    {
        this.app = app;
    }

    private static Dictionary<string, string?> Input() => new()
    {
        ["title"] = "Desk lamp",
        ["description"] = "A working lamp",
        ["authorContact"] = "Contact the author",
        ["meetingPlace"] = "Dormitory lobby"
    };

    private async Task<JsonElement> Create(HttpClient author, object? input = null)
    {
        using var response = await author.PostAsJsonAsync("/api/listings", input ?? Input());
        return await Json(response, HttpStatusCode.Created);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        Assert.Equal(expected, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static string Id(JsonElement listing) => listing.GetProperty("id").GetString()!;

    private static string ReservationId(JsonElement listing) => listing.GetProperty("reservation").GetProperty("id").GetString()!;

    private static void NoReservation(JsonElement listing) =>
        Assert.True(!listing.TryGetProperty("reservation", out var reservation) || reservation.ValueKind == JsonValueKind.Null);

    private static async Task<JsonElement> Get(HttpClient client, string id)
    {
        using var response = await client.GetAsync($"/api/listings/{id}");
        return await Json(response);
    }

    private static async Task<JsonElement> Reserve(HttpClient client, string id, string contact = "Recipient contact")
    {
        using var response = await client.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact });
        return await Json(response);
    }

    [Fact]
    public async Task GuestCannotUseListingRoutes()
    {
        using var guest = app.CreateClient();
        var id = Guid.NewGuid();
        var responses = new[]
        {
            await guest.GetAsync("/api/listings"),
            await guest.GetAsync($"/api/listings/{id}"),
            await guest.PostAsJsonAsync("/api/listings", Input()),
            await guest.PutAsJsonAsync($"/api/listings/{id}", Input()),
            await guest.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact = "Contact" }),
            await guest.PostAsync($"/api/listings/{id}/withdraw", null),
            await guest.GetAsync($"/api/reservations/{id}"),
            await guest.DeleteAsync($"/api/reservations/{id}")
        };
        foreach (var response in responses)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }
    }

    [Fact]
    public async Task UnknownTestIdentityIsNotAuthenticated()
    {
        using var client = app.User(Guid.NewGuid());
        using var response = await client.GetAsync("/api/listings");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task CreateAndEditUseCurrentAuthor()
    {
        using var author = app.User(ListingApp.Author);
        var input = Input();
        var listing = await Create(author, input);
        Assert.Equal(ListingApp.Author, listing.GetProperty("authorId").GetGuid());
        Assert.Equal("available", listing.GetProperty("state").GetString());
        NoReservation(listing);
        input["title"] = "Updated lamp";
        using var edited = await author.PutAsJsonAsync($"/api/listings/{Id(listing)}", input);
        var result = await Json(edited);
        Assert.Equal("Updated lamp", result.GetProperty("title").GetString());
        Assert.Equal(ListingApp.Author, result.GetProperty("authorId").GetGuid());
    }

    [Theory]
    [InlineData("authorId")]
    [InlineData("recipientId")]
    [InlineData("role")]
    public async Task ForgedIdentityFieldsAreRejectedWithoutChanges(string field)
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var input = new Dictionary<string, object?>
        {
            ["title"] = "Forged listing",
            ["description"] = "Text",
            ["authorContact"] = "Contact",
            ["meetingPlace"] = "Lobby"
        };
        input.Add(field, field == "role" ? "Administrator" : ListingApp.Third.ToString());
        using var create = await author.PostAsJsonAsync("/api/listings", input);
        using var edit = await author.PutAsJsonAsync($"/api/listings/{Id(listing)}", input);
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, edit.StatusCode);
        var reserveInput = new Dictionary<string, object?>
        {
            ["contact"] = "Contact"
        };
        reserveInput.Add(field, input[field]);
        using var reserve = await recipient.PostAsJsonAsync($"/api/listings/{Id(listing)}/reservations", reserveInput);
        Assert.Equal(HttpStatusCode.BadRequest, reserve.StatusCode);
        var unchanged = await Get(author, Id(listing));
        Assert.Equal(ListingApp.Author, unchanged.GetProperty("authorId").GetGuid());
        Assert.Equal("Desk lamp", unchanged.GetProperty("title").GetString());
        Assert.Equal("available", unchanged.GetProperty("state").GetString());
        NoReservation(unchanged);
    }

    [Fact]
    public async Task OtherUserAndAdministratorCannotChangeListing()
    {
        using var author = app.User(ListingApp.Author);
        var listing = await Create(author);
        foreach (var user in new[] { ListingApp.Third, ListingApp.Admin })
        {
            using var client = app.User(user);
            var input = Input();
            input["title"] = "Unauthorized edit";
            using var edit = await client.PutAsJsonAsync($"/api/listings/{Id(listing)}", input);
            using var withdraw = await client.PostAsync($"/api/listings/{Id(listing)}/withdraw", null);
            Assert.Equal(HttpStatusCode.Forbidden, edit.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, withdraw.StatusCode);
        }
        var unchanged = await Get(author, Id(listing));
        Assert.Equal("Desk lamp", unchanged.GetProperty("title").GetString());
        Assert.Equal("available", unchanged.GetProperty("state").GetString());
    }

    public static IEnumerable<object?[]> InvalidFields()
    {
        foreach (var field in new[] { "title", "description", "authorContact", "meetingPlace" })
        {
            yield return new object?[] { field, null };
            yield return new object?[] { field, "   " };
        }
        yield return new object?[] { "title", new string('x', 121) };
        yield return new object?[] { "description", new string('x', 4001) };
        yield return new object?[] { "authorContact", new string('x', 301) };
        yield return new object?[] { "meetingPlace", new string('x', 501) };
    }

    [Theory]
    [MemberData(nameof(InvalidFields))]
    public async Task InvalidListingDoesNotCreatePartialRecord(string field, string? value)
    {
        using var author = app.User(ListingApp.Author);
        using var beforeResponse = await author.GetAsync("/api/listings");
        var before = (await Json(beforeResponse)).GetArrayLength();
        var input = Input();
        input[field] = value;
        using var response = await author.PostAsJsonAsync("/api/listings", input);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var afterResponse = await author.GetAsync("/api/listings");
        Assert.Equal(before, (await Json(afterResponse)).GetArrayLength());
        await Create(author);
    }

    [Fact]
    public async Task MaximumFieldLengthsAreAccepted()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var input = new
        {
            title = new string('t', 120),
            description = new string('d', 4000),
            authorContact = new string('a', 300),
            meetingPlace = new string('m', 500)
        };
        var listing = await Create(author, input);
        var reserved = await Reserve(recipient, Id(listing), new string('c', 300));
        Assert.Equal(300, reserved.GetProperty("reservation").GetProperty("contact").GetString()!.Length);
    }

    [Theory]
    [InlineData("{broken-json")]
    [InlineData("{\"title\":12,\"description\":\"text\",\"authorContact\":\"contact\",\"meetingPlace\":\"lobby\"}")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    public async Task MalformedInputReturnsControlledFailure(string body)
    {
        using var author = app.User(ListingApp.Author);
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using var response = await author.PostAsync("/api/listings", content);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadAsStringAsync();
        Assert.False(error.Contains("System.", StringComparison.Ordinal));
        Assert.False(error.Contains("Npgsql", StringComparison.Ordinal));
        await Create(author);
    }

    [Fact]
    public async Task MissingObjectsReturnNotFound()
    {
        using var author = app.User(ListingApp.Author);
        var id = Guid.NewGuid();
        var responses = new[]
        {
            await author.GetAsync($"/api/listings/{id}"),
            await author.PutAsJsonAsync($"/api/listings/{id}", Input()),
            await author.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact = "Contact" }),
            await author.PostAsync($"/api/listings/{id}/withdraw", null),
            await author.GetAsync($"/api/reservations/{id}"),
            await author.DeleteAsync($"/api/reservations/{id}")
        };
        foreach (var response in responses)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            }
        }
    }

    [Fact]
    public async Task MissingBodyAndMalformedIdReturnControlledErrors()
    {
        using var author = app.User(ListingApp.Author);
        using var missing = await author.PostAsync("/api/listings", null);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var invalidId = await author.GetAsync("/api/listings/not-a-guid");
        Assert.Equal(HttpStatusCode.NotFound, invalidId.StatusCode);
        await Create(author);
    }

    [Fact]
    public async Task ReservationRequiresDifferentRecipientAndValidContact()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        using var own = await author.PostAsJsonAsync($"/api/listings/{Id(listing)}/reservations", new { contact = "Contact" });
        Assert.Equal(HttpStatusCode.Conflict, own.StatusCode);
        foreach (var contact in new[] { "", "  ", new string('x', 301) })
        {
            using var invalid = await recipient.PostAsJsonAsync($"/api/listings/{Id(listing)}/reservations", new { contact });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        using var forgedName = await recipient.PostAsJsonAsync($"/api/listings/{Id(listing)}/reservations", new
        {
            contact = "Recipient contact",
            recipientName = "Forged name"
        });
        Assert.Equal(HttpStatusCode.BadRequest, forgedName.StatusCode);
        var reserved = await Reserve(recipient, Id(listing));
        Assert.Equal(ListingApp.Recipient, reserved.GetProperty("reservation").GetProperty("recipientId").GetGuid());
        Assert.Equal("Recipient", reserved.GetProperty("reservation").GetProperty("recipientName").GetString());
        using var repeated = await recipient.PostAsJsonAsync($"/api/listings/{Id(listing)}/reservations", new { contact = "Changed contact" });
        Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        var current = await Get(recipient, Id(listing));
        Assert.Equal(ReservationId(reserved), ReservationId(current));
        Assert.Equal("Recipient contact", current.GetProperty("reservation").GetProperty("contact").GetString());
    }

    [Fact]
    public async Task ConcurrentReservationsProduceExactlyOneWinner()
    {
        using var author = app.User(ListingApp.Author);
        using var first = app.User(ListingApp.Recipient);
        using var second = app.User(ListingApp.Third);
        var listing = await Create(author);
        var id = Id(listing);
        var responses = await Task.WhenAll(
            first.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact = "First contact" }),
            second.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact = "Second contact" }));
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
            var winningIndex = responses[0].StatusCode == HttpStatusCode.OK ? 0 : 1;
            var winner = await Json(responses[winningIndex]);
            var current = await Get(author, id);
            Assert.Equal("reserved", current.GetProperty("state").GetString());
            Assert.Equal(ReservationId(winner), ReservationId(current));
            Assert.Equal(winningIndex == 0 ? ListingApp.Recipient : ListingApp.Third,
                current.GetProperty("reservation").GetProperty("recipientId").GetGuid());
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task PrivateReservationFieldsAreVisibleOnlyToCurrentParties()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var reserved = await Reserve(recipient, Id(listing), "private-recipient-contact");
        var reservationId = ReservationId(reserved);
        foreach (var user in new[] { ListingApp.Author, ListingApp.Recipient, ListingApp.Third, ListingApp.Admin })
        {
            using var client = app.User(user);
            var card = await Get(client, Id(listing));
            using var listResponse = await client.GetAsync("/api/listings");
            var list = await Json(listResponse);
            var entry = list.EnumerateArray().Single(item => Id(item) == Id(listing));
            using var direct = await client.GetAsync($"/api/reservations/{reservationId}");
            if (user == ListingApp.Author || user == ListingApp.Recipient)
            {
                Assert.Equal(reservationId, ReservationId(card));
                Assert.Equal(reservationId, ReservationId(entry));
                Assert.Equal(HttpStatusCode.OK, direct.StatusCode);
            }
            else
            {
                NoReservation(card);
                NoReservation(entry);
                Assert.Equal(HttpStatusCode.NotFound, direct.StatusCode);
                Assert.False(card.GetRawText().Contains("private-recipient-contact", StringComparison.Ordinal));
                Assert.False(entry.GetRawText().Contains(reservationId, StringComparison.Ordinal));
            }
            Assert.Equal("Contact the author", card.GetProperty("authorContact").GetString());
            Assert.Equal("Dormitory lobby", card.GetProperty("meetingPlace").GetString());
        }
    }

    [Fact]
    public async Task OnlyRecipientCanCancelAndOldDataDisappears()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var reserved = await Reserve(recipient, Id(listing), "old-private-contact");
        var reservationId = ReservationId(reserved);
        foreach (var user in new[] { ListingApp.Author, ListingApp.Third, ListingApp.Admin })
        {
            using var client = app.User(user);
            using var denied = await client.DeleteAsync($"/api/reservations/{reservationId}");
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        using var cancelled = await recipient.DeleteAsync($"/api/reservations/{reservationId}");
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        var available = await Get(author, Id(listing));
        Assert.Equal("available", available.GetProperty("state").GetString());
        NoReservation(available);
        Assert.False(available.GetRawText().Contains("old-private-contact", StringComparison.Ordinal));
        foreach (var client in new[] { author, recipient })
        {
            using var old = await client.GetAsync($"/api/reservations/{reservationId}");
            Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        }
    }

    [Fact]
    public async Task DelayedCancellationOfR1PreservesR2ForSameRecipient()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var first = await Reserve(recipient, Id(listing), "First contact");
        using var cancelled = await recipient.DeleteAsync($"/api/reservations/{ReservationId(first)}");
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);
        var second = await Reserve(recipient, Id(listing), "Second contact");
        Assert.NotEqual(ReservationId(first), ReservationId(second));
        using var repeated = await recipient.DeleteAsync($"/api/reservations/{ReservationId(first)}");
        Assert.Equal(HttpStatusCode.NotFound, repeated.StatusCode);
        var current = await Get(author, Id(listing));
        Assert.Equal(ReservationId(second), ReservationId(current));
        Assert.Equal("Second contact", current.GetProperty("reservation").GetProperty("contact").GetString());
        using var final = await recipient.DeleteAsync($"/api/reservations/{ReservationId(second)}");
        Assert.Equal(HttpStatusCode.NoContent, final.StatusCode);
        Assert.Equal("available", (await Get(author, Id(listing))).GetProperty("state").GetString());
    }

    [Fact]
    public async Task ReservedListingCannotBeEdited()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var reserved = await Reserve(recipient, Id(listing));
        var input = Input();
        input["title"] = "Changed after reservation";
        input["authorContact"] = "Changed author contact";
        using var denied = await author.PutAsJsonAsync($"/api/listings/{Id(listing)}", input);
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var current = await Get(author, Id(listing));
        Assert.Equal("Desk lamp", current.GetProperty("title").GetString());
        Assert.Equal("Contact the author", current.GetProperty("authorContact").GetString());
        Assert.Equal(ReservationId(reserved), ReservationId(current));
    }

    [Fact]
    public async Task WithdrawalClearsReservationAndIsVisibleOnlyToAuthor()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var reserved = await Reserve(recipient, Id(listing), "withdrawn-private-contact");
        using var withdraw = await author.PostAsync($"/api/listings/{Id(listing)}/withdraw", null);
        var withdrawn = await Json(withdraw);
        Assert.Equal("withdrawn", withdrawn.GetProperty("state").GetString());
        NoReservation(withdrawn);
        foreach (var user in new[] { ListingApp.Recipient, ListingApp.Third, ListingApp.Admin })
        {
            using var client = app.User(user);
            using var card = await client.GetAsync($"/api/listings/{Id(listing)}");
            Assert.Equal(HttpStatusCode.NotFound, card.StatusCode);
            using var listResponse = await client.GetAsync("/api/listings");
            var list = await Json(listResponse);
            Assert.DoesNotContain(list.EnumerateArray(), item => Id(item) == Id(listing));
            using var reserve = await client.PostAsJsonAsync($"/api/listings/{Id(listing)}/reservations", new { contact = "Contact" });
            Assert.Equal(HttpStatusCode.NotFound, reserve.StatusCode);
        }
        using var old = await author.GetAsync($"/api/reservations/{ReservationId(reserved)}");
        Assert.Equal(HttpStatusCode.NotFound, old.StatusCode);
        using var oldCancel = await recipient.DeleteAsync($"/api/reservations/{ReservationId(reserved)}");
        Assert.Equal(HttpStatusCode.NotFound, oldCancel.StatusCode);
        var own = await Get(author, Id(listing));
        Assert.Equal("withdrawn", own.GetProperty("state").GetString());
        NoReservation(own);
        using var edit = await author.PutAsJsonAsync($"/api/listings/{Id(listing)}", Input());
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
    }

    [Fact]
    public async Task SqlLikeStringsRemainLiteralData()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        const string literal = "'; DROP TABLE listings; --";
        var listing = await Create(author, new
        {
            title = literal,
            description = literal,
            authorContact = literal,
            meetingPlace = literal
        });
        var current = await Get(author, Id(listing));
        foreach (var field in new[] { "title", "description", "authorContact", "meetingPlace" })
        {
            Assert.Equal(literal, current.GetProperty(field).GetString());
        }
        var reserved = await Reserve(recipient, Id(listing), literal);
        Assert.Equal(literal, reserved.GetProperty("reservation").GetProperty("contact").GetString());
        await Create(author);
    }

    [Fact]
    public async Task FailedSaveRollsBackAndDoesNotExposeDatabaseDetails()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var id = Guid.Parse(Id(listing));
        await using var connection = await app.Database();
        var function = "fail_reservation_" + id.ToString("N");
        var trigger = "reject_reservation_" + id.ToString("N");
        await using (var install = new NpgsqlCommand($"""
            CREATE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                IF NEW.id = '{id}'::uuid AND NEW.state = 'reserved' THEN
                    RAISE EXCEPTION 'private-database-detail';
                END IF;
                RETURN NEW;
            END;
            $body$;
            CREATE TRIGGER {trigger} BEFORE UPDATE ON listings
                FOR EACH ROW EXECUTE FUNCTION {function}();
            """, connection))
        {
            await install.ExecuteNonQueryAsync();
        }
        var logStart = app.Logs.Count;
        try
        {
            using var failed = await recipient.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact = "private-failed-contact" });
            Assert.Contains(failed.StatusCode, new[] { HttpStatusCode.InternalServerError, HttpStatusCode.ServiceUnavailable });
            var error = await failed.Content.ReadAsStringAsync();
            Assert.False(error.Contains("private-database-detail", StringComparison.Ordinal));
            Assert.False(error.Contains("Npgsql", StringComparison.Ordinal));
            Assert.False(error.Contains("SELECT ", StringComparison.OrdinalIgnoreCase));
            var current = await Get(author, id.ToString());
            Assert.Equal("available", current.GetProperty("state").GetString());
            NoReservation(current);
            var logs = app.Logs.Since(logStart);
            Assert.False(logs.Contains("private-database-detail", StringComparison.Ordinal));
            Assert.False(logs.Contains("private-failed-contact", StringComparison.Ordinal));
        }
        finally
        {
            await using var remove = new NpgsqlCommand($"DROP TRIGGER {trigger} ON listings; DROP FUNCTION {function}();", connection);
            await remove.ExecuteNonQueryAsync();
        }
        await Reserve(recipient, id.ToString());
    }

    [Fact]
    public async Task ConcurrentReservationAndWithdrawalLeaveNoActiveReservation()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var id = Id(listing);
        var reserveTask = recipient.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact = "Contact" });
        var withdrawTask = author.PostAsync($"/api/listings/{id}/withdraw", null);
        await Task.WhenAll(reserveTask, withdrawTask);
        using var reserved = await reserveTask;
        using var withdrawn = await withdrawTask;
        Assert.Equal(HttpStatusCode.OK, withdrawn.StatusCode);
        Assert.Contains(reserved.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Conflict });
        var current = await Get(author, id);
        Assert.Equal("withdrawn", current.GetProperty("state").GetString());
        NoReservation(current);
    }

    [Fact]
    public async Task ConcurrentCancellationAndWithdrawalCannotRepublishListing()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var reserved = await Reserve(recipient, Id(listing));
        var cancelTask = recipient.DeleteAsync($"/api/reservations/{ReservationId(reserved)}");
        var withdrawTask = author.PostAsync($"/api/listings/{Id(listing)}/withdraw", null);
        await Task.WhenAll(cancelTask, withdrawTask);
        using var cancelled = await cancelTask;
        using var withdrawn = await withdrawTask;
        Assert.Equal(HttpStatusCode.OK, withdrawn.StatusCode);
        Assert.Contains(cancelled.StatusCode, new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound, HttpStatusCode.Conflict });
        var current = await Get(author, Id(listing));
        Assert.Equal("withdrawn", current.GetProperty("state").GetString());
        NoReservation(current);
    }

    [Fact]
    public async Task ConcurrentEditAndReservationUseOneConsistentListing()
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var input = Input();
        input["title"] = "Edited before reservation";
        var editTask = author.PutAsJsonAsync($"/api/listings/{Id(listing)}", input);
        var reserveTask = recipient.PostAsJsonAsync($"/api/listings/{Id(listing)}/reservations", new { contact = "Contact" });
        await Task.WhenAll(editTask, reserveTask);
        using var edited = await editTask;
        using var reserved = await reserveTask;
        Assert.Equal(HttpStatusCode.OK, reserved.StatusCode);
        Assert.Contains(edited.StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.Conflict });
        var reservedListing = await Json(reserved);
        var current = await Get(author, Id(listing));
        Assert.Equal(reservedListing.GetProperty("title").GetString(), current.GetProperty("title").GetString());
        Assert.Equal(edited.StatusCode == HttpStatusCode.OK ? "Edited before reservation" : "Desk lamp",
            current.GetProperty("title").GetString());
    }

    [Theory]
    [InlineData("reserve", HttpStatusCode.NotFound)]
    [InlineData("edit", HttpStatusCode.Conflict)]
    [InlineData("cancel", HttpStatusCode.NotFound)]
    public async Task WaitingMutationChecksStateAfterRowLock(string action, HttpStatusCode expected)
    {
        using var author = app.User(ListingApp.Author);
        using var recipient = app.User(ListingApp.Recipient);
        var listing = await Create(author);
        var id = Guid.Parse(Id(listing));
        var oldReservation = "";
        if (action == "cancel")
        {
            oldReservation = ReservationId(await Reserve(recipient, id.ToString(), "Old contact"));
        }

        await using var holder = await app.Database();
        await using var transaction = await holder.BeginTransactionAsync();
        await using (var locked = new NpgsqlCommand("SELECT id FROM listings WHERE id = @id FOR UPDATE", holder, transaction))
        {
            locked.Parameters.AddWithValue("id", id);
            Assert.Equal(id, await locked.ExecuteScalarAsync());
        }

        Task<HttpResponseMessage> request;
        if (action == "reserve")
        {
            request = recipient.PostAsJsonAsync($"/api/listings/{id}/reservations", new { contact = "Queued contact" });
        }
        else if (action == "edit")
        {
            var input = Input();
            input["title"] = "Queued edit";
            request = author.PutAsJsonAsync($"/api/listings/{id}", input);
        }
        else
        {
            request = recipient.DeleteAsync($"/api/reservations/{oldReservation}");
        }

        await WaitForRowLock(holder.ProcessID, request);
        Assert.False(request.IsCompleted);
        var nextReservation = Guid.NewGuid();
        if (action == "reserve")
        {
            await using var change = new NpgsqlCommand("""
                UPDATE listings SET state = 'withdrawn', reservation_id = NULL,
                    recipient_id = NULL, recipient_name = NULL, recipient_contact = NULL
                WHERE id = @id
                """, holder, transaction);
            change.Parameters.AddWithValue("id", id);
            await change.ExecuteNonQueryAsync();
        }
        else
        {
            await using var change = new NpgsqlCommand("""
                UPDATE listings SET state = 'reserved', reservation_id = @reservation,
                    recipient_id = @recipient, recipient_name = 'Recipient', recipient_contact = 'New contact'
                WHERE id = @id
                """, holder, transaction);
            change.Parameters.AddWithValue("id", id);
            change.Parameters.AddWithValue("reservation", nextReservation);
            change.Parameters.AddWithValue("recipient", ListingApp.Recipient);
            await change.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
        using var response = await request;
        Assert.Equal(expected, response.StatusCode);
        var current = await Get(author, id.ToString());
        if (action == "reserve")
        {
            Assert.Equal("withdrawn", current.GetProperty("state").GetString());
            NoReservation(current);
        }
        else
        {
            Assert.Equal("reserved", current.GetProperty("state").GetString());
            Assert.Equal(nextReservation.ToString(), ReservationId(current));
            Assert.Equal("New contact", current.GetProperty("reservation").GetProperty("contact").GetString());
            Assert.Equal("Desk lamp", current.GetProperty("title").GetString());
        }
    }

    private async Task WaitForRowLock(int blocker, Task<HttpResponseMessage> request)
    {
        await using var observer = await app.Database();
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(10))
        {
            await using var command = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM pg_stat_activity
                    WHERE @blocker = ANY(pg_blocking_pids(pid))
                )
                """, observer);
            command.Parameters.AddWithValue("blocker", blocker);
            if (await command.ExecuteScalarAsync() is true)
            {
                return;
            }
            if (request.IsCompleted)
            {
                throw new InvalidOperationException("The request completed without waiting for the locked row");
            }
            await Task.Delay(20);
        }
        throw new TimeoutException("The request did not reach the locked row");
    }

    [Fact]
    public async Task DataRemainsAfterApplicationRestart()
    {
        JsonElement listing;
        using (var initial = new ListingApp())
        {
            using var author = initial.User(ListingApp.Author);
            listing = await Create(author);
        }
        using var restarted = new ListingApp();
        using var restartedAuthor = restarted.User(ListingApp.Author);
        var current = await Get(restartedAuthor, Id(listing));
        Assert.Equal(Id(listing), Id(current));
        Assert.Equal("Desk lamp", current.GetProperty("title").GetString());
        Assert.Equal("available", current.GetProperty("state").GetString());
    }
}
