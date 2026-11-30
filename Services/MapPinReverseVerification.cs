using System.Text.Json;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>Checks whether reverse-geocoding evidence is consistent with a customer pin.
/// The returned provider coordinates are evidence only and never replace the selected pin.</summary>
public static class MapPinReverseVerification
{
    // A nearby result can describe the same area, but cannot establish venue ownership or identity.
    // Beyond this conservative tolerance the address must be resolved by Staff.
    public const double MaximumResultDistanceKm = 1d;
    public const string ConfirmedPinPrefix = "Confirmed map pin near ";

    public static async Task<bool> IsConsistentAsync(IGeocodingService geocoder,
        IVenueDistanceService distanceService, double latitude, double longitude,
        CancellationToken cancellationToken = default)
        => await FindConsistentAsync(geocoder, distanceService, latitude, longitude, cancellationToken) != null;

    /// <summary>Returns the provider's independently verified nearby address for a customer pin.</summary>
    public static async Task<GeocodingResult?> FindConsistentAsync(IGeocodingService geocoder,
        IVenueDistanceService distanceService, double latitude, double longitude,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await geocoder.ReverseAsync(latitude, longitude, cancellationToken);
            return result != null
                && result.IsPrecise
                && !string.IsNullOrWhiteSpace(result.DisplayName)
                && ConfirmedPinPrefix.Length + result.DisplayName.Trim().Length <= 500
                && string.Equals(result.CountryCode, "ph", StringComparison.OrdinalIgnoreCase)
                && VenueLocationPolicy.HasCoordinatePair(result.Latitude, result.Longitude)
                && VenueLocationPolicy.InPhilippines(result.Latitude, result.Longitude)
                && distanceService.Calculate(latitude, longitude, result.Latitude, result.Longitude).DistanceKm <= MaximumResultDistanceKm
                    ? result : null;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException
            or JsonException or InvalidOperationException or FormatException)
        {
            // No provider data or exception text is exposed. Staff review remains required.
            return null;
        }
    }
}
