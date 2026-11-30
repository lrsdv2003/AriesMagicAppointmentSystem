using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace AriesMagicAppointmentSystem.Services;

public sealed class GeoapifyGeocodingService(HttpClient httpClient, IMemoryCache cache, IOptions<GeoapifyOptions> options) : IGeocodingService
{
    public bool SupportsAutocomplete => true;
    public string ProviderName => "Geoapify";
    public string AttributionText => "Search data © Geoapify";
    public string AttributionUrl => "https://www.geoapify.com/";

    public Task<IReadOnlyList<GeocodingResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
        => GetResultsAsync(query, null, cancellationToken);

    public async Task<GeocodingResult?> ReverseAsync(double latitude, double longitude, CancellationToken cancellationToken = default)
    {
        if (!VenueLocationPolicy.InPhilippines(latitude, longitude)) return null;
        var key = $"geoapify:reverse:{latitude:F6}:{longitude:F6}";
        return await cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12);
            var values = await RequestAsync($"v1/geocode/reverse?format=json&filter=countrycode:ph&lat={latitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}&lon={longitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}", cancellationToken);
            return values.FirstOrDefault();
        });
    }

    private async Task<IReadOnlyList<GeocodingResult>> GetResultsAsync(string query, object? _, CancellationToken cancellationToken)
    {
        var normalized = string.Join(" ", (query ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length is < 3 or > 180) return Array.Empty<GeocodingResult>();
        var key = "geoapify:search:" + normalized.ToUpperInvariant();
        return await cache.GetOrCreateAsync<IReadOnlyList<GeocodingResult>>(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12);
            return await RequestAsync($"v1/geocode/autocomplete?format=json&filter=countrycode:ph&limit=8&text={Uri.EscapeDataString(normalized)}", cancellationToken);
        }) ?? Array.Empty<GeocodingResult>();
    }

    private async Task<IReadOnlyList<GeocodingResult>> RequestAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.ApiKey)) throw new InvalidOperationException("Geoapify is not configured.");
        httpClient.BaseAddress ??= new Uri("https://api.geoapify.com/");
        using var response = await httpClient.GetAsync(path + "&apiKey=" + Uri.EscapeDataString(options.Value.ApiKey), cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (!json.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return Array.Empty<GeocodingResult>();
        return results.EnumerateArray().Select(item =>
        {
            var lat = item.TryGetProperty("lat", out var latValue) ? latValue.GetDouble() : double.NaN;
            var lon = item.TryGetProperty("lon", out var lonValue) ? lonValue.GetDouble() : double.NaN;
            var country = item.TryGetProperty("country_code", out var code) ? code.GetString() : null;
            var type = item.TryGetProperty("result_type", out var resultType) ? resultType.GetString() : null;
            // Only venue-level results can verify a customer's location. Unknown, missing,
            // administrative and street-level types must not become a verified venue.
            var precise = type?.ToLowerInvariant() is "building" or "house" or "amenity";
            var name = item.TryGetProperty("formatted", out var formatted) ? formatted.GetString() ?? "Selected venue" : "Selected venue";
            return new GeocodingResult(name, lat, lon, precise, country);
        }).Where(r => VenueLocationPolicy.InPhilippines(r.Latitude, r.Longitude) && string.Equals(r.CountryCode, "ph", StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
