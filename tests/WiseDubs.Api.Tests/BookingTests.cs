using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using Xunit;

namespace WiseDubs.Api.Tests;

[Collection("DatabaseSuite")]
public sealed class BookingTests : IAsyncLifetime
{
    private const string Password = "correct-horse-battery";

    private readonly AuthApp app;

    public BookingTests(BookingDatabaseFixture database) => app = database.App;

    public async Task InitializeAsync()
    {
        using var startup = app.CreateClient();
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand(
            "TRUNCATE sessions, accounts, attempt_events, ip_guard, rooms, bookings", connection);
        await command.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task GuestCannotReachRoomsOrBookings()
    {
        using var guest = Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/rooms")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await guest.GetAsync($"/api/rooms/{Guid.NewGuid()}/availability")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.GetAsync("/api/me/bookings")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await guest.PostAsJsonAsync("/api/bookings", NewBooking(Guid.NewGuid().ToString(), Iso(Utc(60))))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await guest.PostAsJsonAsync("/api/rooms", new { displayName = "X", building = "Y" })).StatusCode);
    }

    [Fact]
    public async Task OnlyAdministratorAddsAndRemovesRooms()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "plain@example.test"));
        using var admin = Client();
        Bearer(admin, await RegisteredToken(admin, "chief@example.test"));
        await GrantAdminAsync("chief@example.test");

        Assert.Equal(HttpStatusCode.Forbidden,
            (await user.PostAsJsonAsync("/api/rooms", new { displayName = "Hall", building = "B" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.DeleteAsync($"/api/rooms/{Guid.NewGuid()}")).StatusCode);

        using var added = await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Seminar Hall", building = "Building A" });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var room = await Body(added);
        var roomId = room.GetProperty("id").GetString()!;
        Assert.Equal("Seminar Hall", room.GetProperty("displayName").GetString());
        Assert.Equal("Building A", room.GetProperty("building").GetString());

        var catalog = await Body(await user.GetAsync("/api/rooms"));
        Assert.Equal(1, catalog.GetArrayLength());
        Assert.Equal(roomId, catalog[0].GetProperty("id").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/rooms/{roomId}")).StatusCode);
        Assert.Equal(0, (await Body(await user.GetAsync("/api/rooms"))).GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound,
            (await user.GetAsync($"/api/rooms/{roomId}/availability")).StatusCode);

        using var recreated = await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Seminar Hall", building = "Building A" });
        Assert.Equal(HttpStatusCode.Created, recreated.StatusCode);
        var sameId = (await Body(recreated)).GetProperty("id").GetString();
        Assert.NotEqual(roomId, sameId);
        var refused = await user.PostAsJsonAsync("/api/bookings", NewBooking(roomId, Iso(Utc(120))));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("room_removed", (await Body(refused)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task RoomRemovalNeedsFreeSchedule()
    {
        using var admin = Client();
        Bearer(admin, await RegisteredToken(admin, "chief@example.test"));
        await GrantAdminAsync("chief@example.test");
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));

        var roomId = (await Body(await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Music", building = "B2" }))).GetProperty("id").GetString()!;
        var bookingId = (await Body(await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId, Iso(Utc(60)))))).GetProperty("id").GetString()!;

        var removal = await admin.DeleteAsync($"/api/rooms/{roomId}");
        Assert.Equal(HttpStatusCode.Conflict, removal.StatusCode);
        Assert.Equal("room_in_use", (await Body(removal)).GetProperty("error").GetString());
        Assert.Equal(1, (await Body(await user.GetAsync("/api/rooms"))).GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent, (await user.DeleteAsync($"/api/bookings/{bookingId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/rooms/{roomId}")).StatusCode);

        var history = await Body(await user.GetAsync("/api/me/bookings"));
        Assert.Equal(1, history.GetArrayLength());
        Assert.Equal("Music", history[0].GetProperty("roomName").GetString());
    }

    [Fact]
    public async Task DateWithoutTimezoneIsRejected()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "timezone@example.test"));
        var roomId = Guid.NewGuid();
        await SeedRoomAsync(roomId);

        using var response = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), "31-December-2027 10:00"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateValidatesFieldsAndPastStart()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var roomId = Guid.NewGuid();
        await SeedRoomAsync(roomId);

        foreach (var bad in new[]
                 {
                     new { roomId = roomId.ToString(), startsAt = Iso(Utc(30)), durationMinutes = 4 },
                     new { roomId = roomId.ToString(), startsAt = Iso(Utc(30)), durationMinutes = 361 },
                     new { roomId = roomId.ToString(), startsAt = "2027-05-01T10:00:00", durationMinutes = 60 },
                     new { roomId = roomId.ToString(), startsAt = "not-a-time", durationMinutes = 60 },
                     new { roomId = roomId.ToString(), startsAt = "9999-12-31T23:59:59Z", durationMinutes = 60 },
                     new { roomId = "nope", startsAt = Iso(Utc(30)), durationMinutes = 60 },
                 })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await user.PostAsJsonAsync("/api/bookings", bad)).StatusCode);
        }

        using (var extraField = await user.PostAsJsonAsync("/api/bookings",
            new { roomId = roomId.ToString(), startsAt = Iso(Utc(30)), durationMinutes = 60, surprise = 1 }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, extraField.StatusCode);
        }

        using (var longPurpose = await user.PostAsJsonAsync("/api/bookings",
            new { roomId = roomId.ToString(), startsAt = Iso(Utc(30)), durationMinutes = 60, purpose = new string('x', 301) }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, longPurpose.StatusCode);
        }

        var past = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(DateTime.UtcNow.AddMinutes(-2))));
        Assert.Equal(HttpStatusCode.Conflict, past.StatusCode);
        Assert.Equal("past_start", (await Body(past)).GetProperty("error").GetString());
        Assert.Equal(0L, await Scalar<long>("SELECT count(*) FROM bookings"));
    }

    [Fact]
    public async Task OverlapsRejectedWhileNeighboursAndOtherRoomsPass()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await SeedRoomAsync(first, "First");
        await SeedRoomAsync(second, "Second");
        var day = DateTime.UtcNow.Date.AddDays(10);

        using var booked = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(first.ToString(), Iso(day.AddHours(7))));
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);

        Assert.Equal(HttpStatusCode.Conflict,
            (await user.PostAsJsonAsync("/api/bookings", NewBooking(first.ToString(), Iso(day.AddHours(7))))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await user.PostAsJsonAsync("/api/bookings", NewBooking(first.ToString(), Iso(day.AddHours(7.5))))).StatusCode);

        Assert.Equal(HttpStatusCode.Created,
            (await user.PostAsJsonAsync("/api/bookings", NewBooking(first.ToString(), Iso(day.AddHours(8))))).StatusCode);
        Assert.Equal(HttpStatusCode.Created,
            (await user.PostAsJsonAsync("/api/bookings", NewBooking(first.ToString(), Iso(day.AddHours(6))))).StatusCode);
        using var otherRoom = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(second.ToString(), Iso(day.AddDays(1).AddHours(7.5))));
        Assert.Equal(HttpStatusCode.Created, otherRoom.StatusCode);

        var occupancy = await Body(await user.GetAsync($"/api/rooms/{first}/availability"));
        Assert.Equal(3, occupancy.GetProperty("occupancy").GetArrayLength());
        Assert.False(occupancy.GetRawText().Contains("purpose", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcurrentCreationsElectSingleWinner()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var roomId = Guid.NewGuid();
        await SeedRoomAsync(roomId);

        var attempts = await Task.WhenAll(
            user.PostAsJsonAsync("/api/bookings", NewBooking(roomId.ToString(), Iso(Utc(90)))),
            user.PostAsJsonAsync("/api/bookings", NewBooking(roomId.ToString(), Iso(Utc(90)))));
        var codes = attempts.Select(attempt => attempt.StatusCode).ToArray();
        Assert.Equal(1, codes.Count(code => code == HttpStatusCode.Created));
        Assert.Equal(1, codes.Count(code => code == HttpStatusCode.Conflict));
        Assert.Equal(1L, await Scalar<long>("SELECT count(*) FROM bookings"));
    }

    [Fact]
    public async Task ConcurrentCreateAndTransferElectSingleWinner()
    {
        using var owner = Client();
        Bearer(owner, await RegisteredToken(owner, "owner@example.test"));
        using var rival = Client();
        Bearer(rival, await RegisteredToken(rival, "rival@example.test"));
        var account = await AccountId("owner@example.test");
        var roomId = Guid.NewGuid();
        await SeedRoomAsync(roomId);
        var seededId = Guid.NewGuid();
        await SeedBookingAsync(account, roomId, seededId, Utc(180), Utc(240));

        var moveTask = owner.PatchAsJsonAsync($"/api/bookings/{seededId}",
            MoveBooking(Iso(Utc(100))));
        var createTask = rival.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(Utc(100))));
        var responses = await Task.WhenAll(moveTask, createTask);

        var codes = responses.Select(response => response.StatusCode).ToArray();
        Assert.Equal(1, codes.Count(code => code is HttpStatusCode.Created or HttpStatusCode.OK));
        Assert.Equal(1, codes.Count(code => code == HttpStatusCode.Conflict));
        Assert.Equal(0L, await Scalar<long>("""
            SELECT count(*) FROM bookings b
            WHERE cancelled_at IS NULL AND EXISTS (
                SELECT 1 FROM bookings c
                WHERE c.id <> b.id AND c.room_id = b.room_id AND c.cancelled_at IS NULL
                  AND c.ends_at > b.starts_at AND c.starts_at < b.ends_at)
            """));
    }

    [Fact]
    public async Task OppositeTransfersStayConsistent()
    {
        using var firstOwner = Client();
        Bearer(firstOwner, await RegisteredToken(firstOwner, "first.owner@example.test"));
        using var secondOwner = Client();
        Bearer(secondOwner, await RegisteredToken(secondOwner, "second.owner@example.test"));
        var firstRoom = Guid.NewGuid();
        var secondRoom = Guid.NewGuid();
        await SeedRoomAsync(firstRoom, "First room");
        await SeedRoomAsync(secondRoom, "Second room");
        var firstBooking = Guid.NewGuid();
        var secondBooking = Guid.NewGuid();
        await SeedBookingAsync(await AccountId("first.owner@example.test"), firstRoom, firstBooking,
            Utc(60), Utc(120));
        await SeedBookingAsync(await AccountId("second.owner@example.test"), secondRoom, secondBooking,
            Utc(180), Utc(240));

        // Both requests lock the same pair of rooms in ascending ID order, but move in opposite directions.
        var swapFirst = firstOwner.PatchAsJsonAsync($"/api/bookings/{firstBooking}",
            MoveBooking(Iso(Utc(300)), roomId: secondRoom.ToString()));
        var swapSecond = secondOwner.PatchAsJsonAsync($"/api/bookings/{secondBooking}",
            MoveBooking(Iso(Utc(300)), roomId: firstRoom.ToString()));
        var responses = await Task.WhenAll(swapFirst, swapSecond);

        Assert.Equal(HttpStatusCode.OK, responses[0].StatusCode);
        Assert.Equal(HttpStatusCode.OK, responses[1].StatusCode);
        Assert.Equal(secondRoom.ToString(),
            (await Body(await firstOwner.GetAsync($"/api/bookings/{firstBooking}")))
                .GetProperty("roomId").GetString());
        Assert.Equal(firstRoom.ToString(),
            (await Body(await secondOwner.GetAsync($"/api/bookings/{secondBooking}")))
                .GetProperty("roomId").GetString());
        Assert.Equal(0L, await Scalar<long>("""
            SELECT count(*) FROM bookings b
            WHERE cancelled_at IS NULL AND EXISTS (
                SELECT 1 FROM bookings c
                WHERE c.id <> b.id AND c.room_id = b.room_id AND c.cancelled_at IS NULL
                  AND c.ends_at > b.starts_at AND c.starts_at < b.ends_at)
            """));
    }

    [Fact]
    public async Task TechnicalFailureKeepsOriginalBooking()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var account = await AccountId("member@example.test");
        var roomId = Guid.NewGuid();
        var otherRoom = Guid.NewGuid();
        await SeedRoomAsync(roomId);
        await SeedRoomAsync(otherRoom, "Spare");
        var bookingId = Guid.NewGuid();
        var originalStart = Utc(60);
        await SeedBookingAsync(account, roomId, bookingId, originalStart, Utc(120));

        var function = "fail_move_" + Guid.NewGuid().ToString("N");
        await Execute($"""
            CREATE FUNCTION {function}() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
                RAISE EXCEPTION 'injected-move-failure';
            END;
            $body$;
            CREATE TRIGGER reject_move BEFORE UPDATE ON bookings
                FOR EACH ROW EXECUTE FUNCTION {function}();
            """);
        try
        {
            using var failed = await user.PatchAsJsonAsync($"/api/bookings/{bookingId}",
                MoveBooking(Iso(Utc(300)), roomId: otherRoom.ToString()));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            var error = await failed.Content.ReadAsStringAsync();
            Assert.False(error.Contains("injected-move-failure", StringComparison.Ordinal));
            Assert.Equal("unavailable", (await Body(failed)).GetProperty("error").GetString());
        }
        finally
        {
            await Execute($"DROP TRIGGER reject_move ON bookings; DROP FUNCTION {function}();");
        }

        var kept = await Body(await user.GetAsync($"/api/bookings/{bookingId}"));
        Assert.Equal(roomId.ToString(), kept.GetProperty("roomId").GetString());
        var keptStart = DateTimeOffset.Parse(kept.GetProperty("startsAt").GetString()!,
            CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal).UtcDateTime;
        Assert.True(Math.Abs((keptStart - originalStart).TotalMilliseconds) < 2);

        using var retried = await user.PatchAsJsonAsync($"/api/bookings/{bookingId}",
            MoveBooking(Iso(Utc(300)), roomId: otherRoom.ToString()));
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
    }

    [Fact]
    public async Task QuotaCoversPastRowsRemovedRoomsAndMoscowMidnight()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
        var nowMsk = TimeZoneInfo.ConvertTime(DateTime.UtcNow, zone);
        // Даты фиксируются веткой по текущему московскому часу: прошедшие слоты возможны только днём.
        var includePastCase = nowMsk.Hour is >= 1 and <= 18;
        var day = includePastCase ? nowMsk.Date : nowMsk.Date.AddDays(1);

        using var admin = Client();
        Bearer(admin, await RegisteredToken(admin, "chief@example.test"));
        await GrantAdminAsync("chief@example.test");
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var account = await AccountId("member@example.test");

        using var liveRoom = await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Live", building = "A" });
        var liveId = Guid.Parse((await Body(liveRoom)).GetProperty("id").GetString()!);
        using var doomedRoom = await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Doomed", building = "B" });
        var doomedId = Guid.Parse((await Body(doomedRoom)).GetProperty("id").GetString()!);

        if (includePastCase)
        {
            var pastStart = Instant($"{day:yyyy-MM-dd}T{nowMsk.Hour - 1:00}:00:00+03:00");
            await SeedBookingAsync(account, doomedId, Guid.NewGuid(), pastStart, pastStart.AddHours(1));
            Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/rooms/{doomedId}")).StatusCode);
        }

        static string Slot(DateTime date, int hour) => $"{date:yyyy-MM-dd}T{hour:00}:00:00+03:00";

        var created = 0;
        var lastCode = HttpStatusCode.Conflict;
        for (var hour = includePastCase ? nowMsk.Hour + 1 : 10; hour <= 23; hour++)
        {
            using var attempt = await user.PostAsJsonAsync("/api/bookings",
                NewBooking(liveId.ToString(), Slot(day, hour)));
            lastCode = attempt.StatusCode;
            if (lastCode != HttpStatusCode.Created) break;
            created++;
        }

        Assert.Equal(includePastCase ? 2 : 3, created);
        Assert.Equal(HttpStatusCode.Conflict, lastCode);

        using var midnight = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(liveId.ToString(), $"{day.AddDays(1):yyyy-MM-dd}T00:10:00+03:00"));
        Assert.Equal(HttpStatusCode.Created, midnight.StatusCode);
    }

    [Fact]
    public async Task MovePreservesOriginalOnConflictAndFullQuota()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var account = await AccountId("member@example.test");
        var roomA = Guid.NewGuid();
        var roomB = Guid.NewGuid();
        await SeedRoomAsync(roomA, "A");
        await SeedRoomAsync(roomB, "B");

        var day = DateTime.UtcNow.Date.AddDays(10);
        await SeedBookingAsync(account, roomA, Guid.NewGuid(), day.AddHours(9), day.AddHours(10));
        await SeedBookingAsync(account, roomB, Guid.NewGuid(), day.AddHours(11), day.AddHours(12));
        foreach (var hour in new[] { 6, 8, 10 })
        {
            await SeedBookingAsync(account, roomB, Guid.NewGuid(),
                day.AddDays(1).AddHours(hour), day.AddDays(1).AddHours(hour + 1));
        }

        using var created = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomA.ToString(), Iso(day.AddHours(7)), purpose: "Owner slot"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var bookingId = (await Body(created)).GetProperty("id").GetString()!;

        var overlap = await user.PatchAsJsonAsync($"/api/bookings/{bookingId}",
            MoveBooking(Iso(day.AddHours(9.5)), roomId: roomA.ToString()));
        Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
        Assert.Equal("interval_conflict", (await Body(overlap)).GetProperty("error").GetString());

        var fullQuota = await user.PatchAsJsonAsync($"/api/bookings/{bookingId}",
            MoveBooking(Iso(day.AddDays(1).AddHours(7.5))));
        Assert.Equal(HttpStatusCode.Conflict, fullQuota.StatusCode);
        Assert.Equal("quota_exceeded", (await Body(fullQuota)).GetProperty("error").GetString());

        var kept = await Body(await user.GetAsync($"/api/bookings/{bookingId}"));
        Assert.Equal(day.AddHours(7),
            DateTimeOffset.Parse(kept.GetProperty("startsAt").GetString()!, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal).UtcDateTime);
        Assert.Equal(JsonValueKind.Null, kept.GetProperty("cancelledAt").ValueKind);

        using var sameDay = await user.PatchAsJsonAsync($"/api/bookings/{bookingId}",
            MoveBooking(Iso(day.AddHours(8))));
        Assert.Equal(HttpStatusCode.OK, sameDay.StatusCode);
        var moved = await Body(sameDay);
        Assert.Equal(roomA.ToString(), moved.GetProperty("roomId").GetString());
        Assert.Equal(day.AddHours(8),
            DateTimeOffset.Parse(moved.GetProperty("startsAt").GetString()!, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal).UtcDateTime);
    }

    [Fact]
    public async Task LateBoundaryRejectsTransferAndCancelAfterWait()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var account = await AccountId("member@example.test");
        var roomId = Guid.NewGuid();
        await SeedRoomAsync(roomId);

        var firstId = Guid.NewGuid();
        var firstStart = DateTime.UtcNow.AddMilliseconds(700);
        await SeedBookingAsync(account, roomId, firstId, firstStart, firstStart.AddHours(1));

        await using var holdConnection = await app.Database();
        await using var hold = await HoldAccountRowAsync(holdConnection, account);
        var moveTask = user.PatchAsJsonAsync($"/api/bookings/{firstId}",
            MoveBooking(Iso(DateTime.UtcNow.AddMinutes(5))));
        await Task.Delay(1200);
        Assert.False(moveTask.IsCompleted);
        await hold.CommitAsync();

        using var moved = await moveTask;
        Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        Assert.Equal("late_window", (await Body(moved)).GetProperty("error").GetString());
        var stored = await Scalar<DateTime>($"SELECT starts_at FROM bookings WHERE id = '{firstId}'");
        Assert.NotEqual(default, stored);
        Assert.True(Math.Abs((stored - firstStart).TotalMilliseconds) < 2);

        var secondId = Guid.NewGuid();
        var secondStart = DateTime.UtcNow.AddMilliseconds(700);
        await SeedBookingAsync(account, roomId, secondId, secondStart, secondStart.AddHours(1));

        await using var secondHoldConnection = await app.Database();
        await using var secondHold = await HoldAccountRowAsync(secondHoldConnection, account);
        var cancelTask = user.DeleteAsync($"/api/bookings/{secondId}");
        await Task.Delay(1200);
        Assert.False(cancelTask.IsCompleted);
        await secondHold.CommitAsync();

        using var cancelled = await cancelTask;
        Assert.Equal(HttpStatusCode.Conflict, cancelled.StatusCode);
        Assert.Equal("late_window", (await Body(cancelled)).GetProperty("error").GetString());
        Assert.Equal(1L, await Scalar<long>(
            $"SELECT count(*) FROM bookings WHERE id = '{secondId}' AND cancelled_at IS NULL"));
    }

    [Fact]
    public async Task RepeatedCancelReleasesExactlyOnce()
    {
        using var user = Client();
        Bearer(user, await RegisteredToken(user, "member@example.test"));
        var day = DateTime.UtcNow.Date.AddDays(1);
        var roomId = Guid.NewGuid();
        await SeedRoomAsync(roomId);

        using var first = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(day.AddHours(6))));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var bookingId = (await Body(first)).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.Created,
            (await user.PostAsJsonAsync("/api/bookings", NewBooking(roomId.ToString(), Iso(day.AddHours(8))))).StatusCode);
        Assert.Equal(HttpStatusCode.Created,
            (await user.PostAsJsonAsync("/api/bookings", NewBooking(roomId.ToString(), Iso(day.AddHours(10))))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await user.DeleteAsync($"/api/bookings/{bookingId}")).StatusCode);
        var cancelledOnce = await Scalar<DateTime>(
            $"SELECT cancelled_at FROM bookings WHERE id = '{bookingId}'");
        Assert.Equal(HttpStatusCode.NoContent, (await user.DeleteAsync($"/api/bookings/{bookingId}")).StatusCode);
        Assert.Equal(cancelledOnce,
            await Scalar<DateTime>($"SELECT cancelled_at FROM bookings WHERE id = '{bookingId}'"));

        using var rebooked = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(day.AddHours(6))));
        Assert.Equal(HttpStatusCode.Created, rebooked.StatusCode);
        var duplicate = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(day.AddHours(6))));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal("interval_conflict", (await Body(duplicate)).GetProperty("error").GetString());
        var beyondQuota = await user.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(day.AddHours(12))));
        Assert.Equal(HttpStatusCode.Conflict, beyondQuota.StatusCode);
        Assert.Equal("quota_exceeded", (await Body(beyondQuota)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task HistoryAndCardsRespectOwnership()
    {
        using var alice = Client();
        Bearer(alice, await RegisteredToken(alice, "alice@example.test"));
        using var bob = Client();
        Bearer(bob, await RegisteredToken(bob, "bob@example.test"));
        using var admin = Client();
        Bearer(admin, await RegisteredToken(admin, "warden@example.test"));
        await GrantAdminAsync("warden@example.test");
        var roomId = Guid.NewGuid();
        await SeedRoomAsync(roomId, "Lounge");

        using var morning = await alice.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(Utc(60)), purpose: "Morning study"));
        var morningId = (await Body(morning)).GetProperty("id").GetString()!;
        using var evening = await alice.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId.ToString(), Iso(Utc(360))));
        var eveningId = (await Body(evening)).GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.NoContent, (await alice.DeleteAsync($"/api/bookings/{eveningId}")).StatusCode);

        var ownHistory = await Body(await alice.GetAsync("/api/me/bookings"));
        Assert.Equal(2, ownHistory.GetArrayLength());
        Assert.Equal(eveningId, ownHistory[0].GetProperty("id").GetString());
        Assert.NotEqual(JsonValueKind.Null, ownHistory[0].GetProperty("cancelledAt").ValueKind);
        Assert.Equal("Morning study", ownHistory[1].GetProperty("purpose").GetString());
        Assert.Equal(0, (await Body(await bob.GetAsync("/api/me/bookings"))).GetArrayLength());

        var foreignCard = await bob.GetAsync($"/api/bookings/{morningId}");
        Assert.Equal(HttpStatusCode.NotFound, foreignCard.StatusCode);
        Assert.Equal("not_found", (await Body(foreignCard)).GetProperty("error").GetString());
        var adminCard = await admin.GetAsync($"/api/bookings/{morningId}");
        Assert.Equal(HttpStatusCode.NotFound, adminCard.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/bookings/{morningId}")).StatusCode);

        var occupancy = await Body(await bob.GetAsync($"/api/rooms/{roomId}/availability"));
        Assert.Equal(1, occupancy.GetProperty("occupancy").GetArrayLength());
        Assert.False(occupancy.GetRawText().Contains("purpose", StringComparison.Ordinal));
        Assert.False(occupancy.GetRawText().Contains("alice", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FullScenarioWithRealLoginAndRoleRevocation()
    {
        using var member = Client();
        Bearer(member, await RegisteredToken(member, "member@example.test"));
        using var stranger = Client();
        Bearer(stranger, await RegisteredToken(stranger, "stranger@example.test"));
        using var admin = Client();
        Bearer(admin, await RegisteredToken(admin, "warden@example.test"));
        await GrantAdminAsync("warden@example.test");

        using var room = await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Game room", building = "Dorm 3" });
        var roomId = (await Body(room)).GetProperty("id").GetString()!;

        using var booked = await member.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId, Iso(Utc(90)), purpose: "Board games"));
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        var bookingId = (await Body(booked)).GetProperty("id").GetString()!;

        var strangerAttempt = await stranger.PostAsJsonAsync("/api/bookings",
            NewBooking(roomId, Iso(Utc(90))));
        Assert.Equal(HttpStatusCode.Conflict, strangerAttempt.StatusCode);
        Assert.Equal("interval_conflict", (await Body(strangerAttempt)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound,
            (await stranger.GetAsync($"/api/bookings/{bookingId}")).StatusCode);

        using var shifted = await member.PatchAsJsonAsync($"/api/bookings/{bookingId}",
            MoveBooking(Iso(Utc(150))));
        Assert.Equal(HttpStatusCode.OK, shifted.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await member.DeleteAsync($"/api/bookings/{bookingId}")).StatusCode);

        var history = await Body(await member.GetAsync("/api/me/bookings"));
        Assert.Equal(1, history.GetArrayLength());
        Assert.NotEqual(JsonValueKind.Null, history[0].GetProperty("cancelledAt").ValueKind);
        Assert.Equal(0, (await Body(await stranger.GetAsync("/api/me/bookings"))).GetArrayLength());

        await Execute("UPDATE accounts SET role = 'User' WHERE email_norm = @email",
            parameters => parameters.AddWithValue("email", "warden@example.test"));
        using var revokedRole = await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Revoked", building = "X" });
        Assert.Equal(HttpStatusCode.Forbidden, revokedRole.StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.PostAsJsonAsync("/api/rooms",
            new { displayName = "Late", building = "X" })).StatusCode);
    }

    private HttpClient Client() => app.CreateClient();

    private static void Bearer(HttpClient client, string token) =>
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

    private static async Task<HttpResponseMessage> Register(HttpClient client, string email,
        string name = "Student One", string password = Password) =>
        await client.PostAsJsonAsync("/api/auth/register",
            new { email, displayName = name, password });

    private static async Task<string> RegisteredToken(HttpClient client, string email)
    {
        using var registered = await Register(client, email);
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        using var loggedIn = await client.PostAsJsonAsync("/api/auth/login",
            new { email, password = Password });
        Assert.Equal(HttpStatusCode.OK, loggedIn.StatusCode);
        using var body = JsonDocument.Parse(await loggedIn.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("accessToken").GetString()!;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private async Task Execute(string sql, Action<NpgsqlParameterCollection>? parameters = null)
    {
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand(sql, connection);
        parameters?.Invoke(command.Parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T?> Scalar<T>(string sql)
    {
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand(sql, connection);
        var result = await command.ExecuteScalarAsync();
        return result is DBNull or null ? default : (T)result!;
    }

    private async Task<Guid> AccountId(string email)
    {
        await using var connection = await app.Database();
        await using var command = new NpgsqlCommand(
            "SELECT id FROM accounts WHERE email_norm = @email", connection);
        command.Parameters.AddWithValue("email", email);
        var result = await command.ExecuteScalarAsync();
        return result is Guid id ? id : throw new InvalidOperationException("account missing");
    }

    private Task SeedRoomAsync(Guid id, string name = "Study room") =>
        Execute("""
            INSERT INTO rooms (id, display_name, building, removed, created_at)
            VALUES (@id, @name, 'Main', false, clock_timestamp())
            """, parameters =>
        {
            parameters.AddWithValue("id", id);
            parameters.AddWithValue("name", name);
        });

    private Task SeedBookingAsync(Guid accountId, Guid roomId, Guid bookingId,
        DateTime startUtc, DateTime endUtc, bool cancelled = false) => Execute("""
        INSERT INTO bookings (id, account_id, room_id, starts_at, ends_at, cancelled_at)
        VALUES (@id, @account, @room, @start, @end,
            CASE WHEN @cancelled THEN clock_timestamp() ELSE NULL END)
        """, parameters =>
    {
        parameters.AddWithValue("id", bookingId);
        parameters.AddWithValue("account", accountId);
        parameters.AddWithValue("room", roomId);
        parameters.AddWithValue("start", startUtc);
        parameters.AddWithValue("end", endUtc);
        parameters.AddWithValue("cancelled", cancelled);
    });

    private Task GrantAdminAsync(string email) =>
        Execute("UPDATE accounts SET role = 'Administrator' WHERE email_norm = @email",
            parameters => parameters.AddWithValue("email", email));

    private static async Task<NpgsqlTransaction> HoldAccountRowAsync(NpgsqlConnection connection, Guid accountId)
    {
        var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand(
            "SELECT 1 FROM accounts WHERE id = @id FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("id", accountId);
            await command.ExecuteNonQueryAsync();
        }

        return transaction;
    }

    private static DateTime Utc(int minutesFromNow) => DateTime.UtcNow.AddMinutes(minutesFromNow);

    private static string Iso(DateTime utc) =>
        utc.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture);

    private static DateTime Instant(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal).UtcDateTime;

    private static object NewBooking(string roomId, string startsAt, int minutes = 60, string? purpose = null) =>
        new { roomId, startsAt, durationMinutes = minutes, purpose };

    private static object MoveBooking(string startsAt, int minutes = 60, string? roomId = null) =>
        roomId is null
            ? new { startsAt, durationMinutes = minutes }
            : new { roomId, startsAt, durationMinutes = minutes };
}
