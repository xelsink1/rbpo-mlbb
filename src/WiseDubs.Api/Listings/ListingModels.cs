using System.Security.Claims;
using System.Text.Json.Serialization;

namespace WiseDubs.Api.Listings;

public record ListingInput(string? Title, string? Description, string? AuthorContact, string? MeetingPlace)
{
    public bool IsValid() => Valid(Title, 120) && Valid(Description, 4000)
        && Valid(AuthorContact, 300) && Valid(MeetingPlace, 500);

    internal static bool Valid(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum;
}

public record ReservationInput(string? Contact);

public record ReservationResponse(Guid Id, Guid RecipientId, string RecipientName, string Contact);

public record ListingResponse(Guid Id, Guid AuthorId, string Title, string Description,
    string AuthorContact, string MeetingPlace, string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReservationResponse? Reservation);

public record ListingUser(Guid Id, string Name)
{
    public static ListingUser? From(ClaimsPrincipal principal)
    {
        if (principal.Identity?.IsAuthenticated != true
            || !Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            || id == Guid.Empty || !ListingInput.Valid(principal.Identity.Name, 120))
        {
            return null;
        }

        return new ListingUser(id, principal.Identity.Name!);
    }
}

internal record Listing(Guid Id, Guid AuthorId, string Title, string Description,
    string AuthorContact, string MeetingPlace, string State, Guid? ReservationId,
    Guid? RecipientId, string? RecipientName, string? RecipientContact)
{
    public ListingResponse For(Guid userId)
    {
        var reservation = State == "reserved" && (userId == AuthorId || userId == RecipientId)
            ? new ReservationResponse(ReservationId!.Value, RecipientId!.Value, RecipientName!, RecipientContact!)
            : null;

        return new ListingResponse(Id, AuthorId, Title, Description, AuthorContact, MeetingPlace, State, reservation);
    }
}

public enum ListingAction { Edit, Reserve, Cancel, Withdraw }

public record ListingResult(int StatusCode, ListingResponse? Listing = null);
