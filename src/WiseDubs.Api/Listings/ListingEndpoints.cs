namespace WiseDubs.Api.Listings;

public static class ListingEndpoints
{
    public static void MapListings(this WebApplication app)
    {
        var api = app.MapGroup("/api").AddEndpointFilter(async (context, next) =>
        {
            var user = ListingUser.From(context.HttpContext.User);
            if (user is null) return Results.StatusCode(401);
            context.HttpContext.Items[typeof(ListingUser)] = user;
            return await next(context);
        });

        api.MapGet("/listings", async (HttpContext context, ListingStore store) =>
            Results.Ok(await store.ListAsync(User(context).Id, context.RequestAborted)));

        api.MapGet("/listings/{id:guid}", async (Guid id, HttpContext context, ListingStore store) =>
        {
            var listing = await store.GetAsync(id, User(context).Id, false, context.RequestAborted);
            return listing is null ? Results.NotFound() : Results.Ok(listing);
        });

        api.MapGet("/reservations/{id:guid}", async (Guid id, HttpContext context, ListingStore store) =>
        {
            var listing = await store.GetAsync(id, User(context).Id, true, context.RequestAborted);
            return listing is null ? Results.NotFound() : Results.Ok(listing);
        });

        api.MapPost("/listings", async (ListingInput input, HttpContext context, ListingStore store) =>
        {
            if (!input.IsValid()) return Results.BadRequest(new { error = "invalid_request" });
            var listing = await store.CreateAsync(input, User(context), context.RequestAborted);
            return Results.Created($"/api/listings/{listing.Id}", listing);
        });

        api.MapPut("/listings/{id:guid}", async (Guid id, ListingInput input, HttpContext context, ListingStore store) =>
        {
            if (!input.IsValid()) return Results.BadRequest(new { error = "invalid_request" });
            return Response(await store.ChangeAsync(id, ListingAction.Edit, User(context), input, null, context.RequestAborted));
        });

        api.MapPost("/listings/{id:guid}/reservations", async (Guid id, ReservationInput input,
            HttpContext context, ListingStore store) =>
        {
            if (!ListingInput.Valid(input.Contact, 300)) return Results.BadRequest(new { error = "invalid_request" });
            return Response(await store.ChangeAsync(id, ListingAction.Reserve, User(context), null, input.Contact, context.RequestAborted));
        });

        api.MapPost("/listings/{id:guid}/withdraw", async (Guid id, HttpContext context, ListingStore store) =>
            Response(await store.ChangeAsync(id, ListingAction.Withdraw, User(context), null, null, context.RequestAborted)));

        api.MapDelete("/reservations/{id:guid}", async (Guid id, HttpContext context, ListingStore store) =>
            Response(await store.ChangeAsync(id, ListingAction.Cancel, User(context), null, null, context.RequestAborted)));
    }

    private static ListingUser User(HttpContext context) => (ListingUser)context.Items[typeof(ListingUser)]!;

    private static IResult Response(ListingResult result) => result.StatusCode == 200
        ? Results.Ok(result.Listing)
        : Results.StatusCode(result.StatusCode);
}
