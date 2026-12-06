namespace WiseDubs.Api.Accounts;

public record RegisterInput(string? Email, string? DisplayName, string? Password);

public record LoginInput(string? Email, string? Password);

public record MeResponse(Guid Id, string DisplayName, string Email, string Role);

public sealed record AccountRow(Guid Id, string Email, string DisplayName, string Role);

public abstract record AuthResult
{
    public sealed record Registered(Guid Id, string DisplayName, string Email) : AuthResult;

    public sealed record LoggedIn(string AccessToken) : AuthResult;

    public sealed record Occupied : AuthResult;

    public sealed record Denied : AuthResult;

    public sealed record Limited : AuthResult;
}

public static class Accounts
{
    public const int MaxEmail = 200;
    public const int MaxDisplayName = 120;
    public const int MaxPassword = 1024;

    public static bool ValidText(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum;

    public static bool ValidPassword(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= MaxPassword;

    public static string NormalizeEmail(string email) => email.Trim().ToLowerInvariant();
}
