namespace AriesMagicAppointmentSystem.Services
{
    public interface IGeocodingService
    {
        bool SupportsAutocomplete { get; }
        string ProviderName { get; }
        string AttributionText { get; }
        string AttributionUrl { get; }
        Task<IReadOnlyList<GeocodingResult>> SearchAsync(string query, CancellationToken cancellationToken = default);
        Task<GeocodingResult?> ReverseAsync(double latitude, double longitude, CancellationToken cancellationToken = default);
    }

    public record GeocodingResult(string DisplayName, double Latitude, double Longitude, bool IsPrecise = true, string? CountryCode = null);
}
