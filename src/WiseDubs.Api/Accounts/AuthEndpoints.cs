namespace WiseDubs.Api.Accounts;

public static class AuthEndpoints
{
    public static void MapAuth(this WebApplication app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapPost("/register", async (RegisterInput input, HttpContext context,
            AccountStore store, CancellationToken cancellationToken) =>
        {
            if (!Accounts.ValidText(input.Email, Accounts.MaxEmail)
                || !Accounts.ValidText(input.DisplayName, Accounts.MaxDisplayName)
                || !Accounts.ValidPassword(input.Password))
            {
                return await Invalid(context, store, "register", null, cancellationToken);
            }

            var result = await store.RegisterAsync(Accounts.NormalizeEmail(input.Email!),
                input.DisplayName!.Trim(), input.Password!, Tokens.Ip(context.Connection.RemoteIpAddress),
                cancellationToken);
            return Response(result);
        });

        group.MapPost("/login", async (LoginInput input, HttpContext context,
            AccountStore store, CancellationToken cancellationToken) =>
        {
            if (!Accounts.ValidPassword(input.Password)
                || !Accounts.ValidText(input.Email, Accounts.MaxEmail))
            {
                return await Invalid(context, store, "login", null, cancellationToken);
            }

            var result = await store.LoginAsync(Accounts.NormalizeEmail(input.Email!), input.Password!,
                Tokens.Ip(context.Connection.RemoteIpAddress), cancellationToken);
            return Response(result);
        });

        group.MapPost("/logout", async (HttpContext context, AccountStore store,
            CancellationToken cancellationToken) =>
        {
            if (!Tokens.TryRead(context.Request, out var token))
            {
                return Results.StatusCode(401);
            }

            return await store.RevokeAsync(Tokens.Hash(token), cancellationToken)
                ? Results.NoContent()
                : Results.StatusCode(401);
        });

        group.MapGet("/me", async (HttpContext context, AccountStore store,
            CancellationToken cancellationToken) =>
        {
            var user = Listings.ListingUser.From(context.User);
            if (user is null)
            {
                return Results.StatusCode(401);
            }

            var account = await store.GetCurrentAsync(user.Id, cancellationToken);
            return account is null
                ? Results.StatusCode(401)
                : Results.Ok(new MeResponse(account.Id, account.DisplayName, account.Email, account.Role));
        });
    }

    private static async Task<IResult> Invalid(HttpContext context, AccountStore store, string kind,
        string? email, CancellationToken cancellationToken)
    {
        var recorded = await store.RecordInvalidAsync(kind, email, Tokens.Ip(context.Connection.RemoteIpAddress),
            cancellationToken);
        return recorded
            ? Results.BadRequest(new { error = "invalid_request" })
            : Results.Json(new { error = "rate_limited" }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    private static IResult Response(AuthResult result) => result switch
    {
        AuthResult.Registered created => Results.Json(
            new { id = created.Id, displayName = created.DisplayName, email = created.Email },
            statusCode: StatusCodes.Status201Created),
        AuthResult.LoggedIn session => Results.Ok(new { accessToken = session.AccessToken }),
        AuthResult.Occupied => Results.Conflict(new { error = "occupied_email" }),
        AuthResult.Denied => Results.StatusCode(401),
        AuthResult.Limited => Results.Json(new { error = "rate_limited" },
            statusCode: StatusCodes.Status429TooManyRequests),
        _ => Results.StatusCode(503)
    };
}
