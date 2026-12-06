using System.Globalization;

namespace WiseDubs.Api.Bookings;

public record RoomInput(string? DisplayName, string? Building)
{
    public bool IsValid() => BookingText.Valid(DisplayName, BookingText.MaxText)
        && BookingText.Valid(Building, BookingText.MaxText);
}

public record BookingInput(string? RoomId, string? StartsAt, int? DurationMinutes, string? Purpose)
{
    public bool ValidForCreate() => Guid.TryParse(RoomId, out _) && ValidWindow && ValidPurpose;

    public bool ValidForMove() => (RoomId is null || Guid.TryParse(RoomId, out _))
        && ValidWindow && ValidPurpose;

    private bool ValidWindow
    {
        get
        {
            var duration = DurationMinutes;
            if (!duration.HasValue || duration.Value < 5 || duration.Value > 360
                || !BookingText.ParseStart(StartsAt, out var start))
            {
                return false;
            }

            return start <= DateTime.MaxValue.AddMinutes(-duration.Value);
        }
    }

    private bool ValidPurpose => Purpose is null || BookingText.Valid(Purpose, BookingText.MaxPurpose);
}

internal static class BookingText
{
    internal const int MaxText = 120;
    internal const int MaxPurpose = 300;

    internal static bool Valid(string? value, int maximum) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= maximum;

    // DateTimeOffset без зоны взял бы пояс машины, поэтому начало без "Z"/"+hh:mm" отвергаем.
    internal static bool ParseStart(string? value, out DateTime utc)
    {
        if (value is not null && value.Length <= 40 && HasZone(value)
            && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            utc = parsed.UtcDateTime;
            return true;
        }

        utc = default;
        return false;
    }

    private static bool HasZone(string value) =>
        value.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
        || value.LastIndexOf('+') > 9 || value.LastIndexOf('-') > 9;
}

public record RoomResponse(Guid Id, string DisplayName, string Building);

public record RoomInterval(DateTime StartsAt, DateTime EndsAt);

public record RoomAvailabilityResponse(Guid Id, string DisplayName, string Building,
    IReadOnlyList<RoomInterval> Occupancy);

public record BookingResponse(Guid Id, Guid RoomId, string RoomName, string Building,
    DateTime StartsAt, DateTime EndsAt, string? Purpose, DateTime? CancelledAt);

public sealed record BookingResult(int StatusCode, BookingResponse? Booking = null, string? Error = null);
