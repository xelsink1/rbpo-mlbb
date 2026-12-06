using WiseDubs.Api.Listings;

namespace WiseDubs.Api.Bookings;

public static class BookingEndpoints
{
    public static void MapBookings(this WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(async (context, next) =>
        {
            var user = ListingUser.From(context.HttpContext.User);
            if (user is null) return Results.StatusCode(401);
            context.HttpContext.Items[typeof(ListingUser)] = user;
            return await next(context);
        });

        api.MapGet("/rooms", async (BookingStore store, CancellationToken cancellationToken) =>
            Results.Ok(await store.ListRoomsAsync(cancellationToken)));

        api.MapPost("/rooms", async (RoomInput input, HttpContext context, BookingStore store,
            CancellationToken cancellationToken) =>
        {
            if (!IsAdministrator(context)) return Denied();
            if (!input.IsValid()) return Invalid();
            var room = await store.AddRoomAsync(input, cancellationToken);
            return Results.Created($"/api/rooms/{room.Id}/availability", room);
        });

        api.MapDelete("/rooms/{id:guid}", async (Guid id, HttpContext context, BookingStore store,
            CancellationToken cancellationToken) =>
        {
            if (!IsAdministrator(context)) return Denied();
            return Response(await store.RemoveRoomAsync(id, User(context).Id, cancellationToken));
        });

        api.MapGet("/rooms/{id:guid}/availability", async (Guid id, BookingStore store,
            CancellationToken cancellationToken) =>
        {
            var availability = await store.AvailabilityAsync(id, cancellationToken);
            return availability is null
                ? Results.Json(new { error = "not_found" }, statusCode: 404)
                : Results.Ok(availability);
        });

        api.MapPost("/bookings", async (BookingInput input, HttpContext context, BookingStore store,
            CancellationToken cancellationToken) =>
        {
            if (!input.ValidForCreate()) return Invalid();
            return Response(await store.CreateBookingAsync(User(context).Id, input, cancellationToken));
        });

        api.MapGet("/bookings/{id:guid}", async (Guid id, HttpContext context, BookingStore store,
            CancellationToken cancellationToken) =>
        {
            var booking = await store.GetBookingAsync(id, User(context).Id, cancellationToken);
            return booking is null
                ? Results.Json(new { error = "not_found" }, statusCode: 404)
                : Results.Ok(booking);
        });

        api.MapMethods("/bookings/{id:guid}", ["PATCH"],
            async (Guid id, BookingInput input, HttpContext context,
            BookingStore store, CancellationToken cancellationToken) =>
        {
            if (!input.ValidForMove()) return Invalid();
            return Response(await store.MoveBookingAsync(id, User(context).Id, input, cancellationToken));
        });

        api.MapDelete("/bookings/{id:guid}", async (Guid id, HttpContext context, BookingStore store,
            CancellationToken cancellationToken) =>
            Response(await store.CancelBookingAsync(id, User(context).Id, cancellationToken)));

        api.MapGet("/me/bookings", async (HttpContext context, BookingStore store,
            CancellationToken cancellationToken) =>
            Results.Ok(await store.HistoryAsync(User(context).Id, cancellationToken)));
    }

    private static bool IsAdministrator(HttpContext context) => context.User.IsInRole("Administrator");

    private static ListingUser User(HttpContext context) =>
        (ListingUser)context.Items[typeof(ListingUser)]!;

    private static IResult Invalid() => Results.BadRequest(new { error = "invalid_request" });

    private static IResult Denied() => Results.Json(new { error = "forbidden" }, statusCode: 403);

    private static IResult Response(BookingResult result) => result.StatusCode switch
    {
        200 => Results.Ok(result.Booking),
        201 => Results.Created($"/api/bookings/{result.Booking!.Id}", result.Booking),
        204 => Results.NoContent(),
        _ => Results.Json(new { error = result.Error ?? "conflict" }, statusCode: result.StatusCode)
    };
}
