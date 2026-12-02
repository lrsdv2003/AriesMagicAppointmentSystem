using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Server-side search on explicit user submission only. The public Nominatim endpoint
/// prohibits autocomplete and limits all traffic to one request per second.
/// </summary>
public sealed class NominatimGeocodingService : IGeocodingService
{
    private readonly HttpClient _httpClient;
    private static readonly SemaphoreSlim RequestGate = new(1, 1);
    private static DateTimeOffset _lastRequestUtc = DateTimeOffset.MinValue;
    private static readonly ConcurrentDictionary<string, (DateTimeOffset Until, IReadOnlyList<GeocodingResult> Results)> Cache = new();

    public NominatimGeocodingService(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _httpClient.BaseAddress = new Uri("https://nominatim.openstreetmap.org/");
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("AriesMagicAppointmentSystem", "1.1"));
        _httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en-PH,en;q=0.8");
    }

    public bool SupportsAutocomplete => false;
    public string ProviderName => "Nominatim";
    public string AttributionText => "Search data © OpenStreetMap contributors, Nominatim";
    public string AttributionUrl => "https://www.openstreetmap.org/copyright";

    public async Task<IReadOnlyList<GeocodingResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var normalized = string.Join(" ", (query ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (normalized.Length is < 3 or > 180) return Array.Empty<GeocodingResult>();
        var cacheKey = normalized.ToLowerInvariant();
        if (Cache.TryGetValue(cacheKey, out var hit) && hit.Until > DateTimeOffset.UtcNow)
            return hit.Results;

        await RequestGate.WaitAsync(cancellationToken);
        try
        {
            if (Cache.TryGetValue(cacheKey, out hit) && hit.Until > DateTimeOffset.UtcNow)
                return hit.Results;
            var remaining = TimeSpan.FromMilliseconds(1100) - (DateTimeOffset.UtcNow - _lastRequestUtc);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, cancellationToken);
            _lastRequestUtc = DateTimeOffset.UtcNow;

            // Country filter prevents non-PH names without imposing a restrictive Manila viewbox.
            var url = "search?format=jsonv2&addressdetails=1&dedupe=1&limit=8&countrycodes=ph&q="
                      + Uri.EscapeDataString(normalized);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            using var response = await _httpClient.GetAsync(url, timeout.Token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            var list = new List<GeocodingResult>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("lat", out var latitude) ||
                    !item.TryGetProperty("lon", out var longitude) ||
                    !double.TryParse(latitude.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lat) ||
                    !double.TryParse(longitude.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var lon) ||
                    !VenueLocationPolicy.InPhilippines(lat, lon))
                    continue;
                var name = item.TryGetProperty("display_name", out var title)
                    ? title.GetString() ?? normalized : normalized;
                if (name.Length > 350) name = name[..350];
                var type = item.TryGetProperty("addresstype", out var kind)
                    ? kind.GetString() ?? "" : "";
                var precise = IsPreciseVenueType(type);
                var country = item.TryGetProperty("address", out var address)
                    && address.TryGetProperty("country_code", out var countryCode) ? countryCode.GetString() : null;
                list.Add(new GeocodingResult(name,lat,lon,precise,country));
            }
            IReadOnlyList<GeocodingResult> results = list;
            if (Cache.Count > 250) Cache.Clear();
            Cache[cacheKey] = (DateTimeOffset.UtcNow.AddMinutes(list.Count > 0 ? 60 : 5), results);
            return results;
        }
        finally { RequestGate.Release(); }
    }

    public async Task<GeocodingResult?> ReverseAsync(double latitude, double longitude, CancellationToken cancellationToken = default)
    {
        if (!VenueLocationPolicy.InPhilippines(latitude, longitude)) return null;
        var url = $"reverse?format=jsonv2&addressdetails=1&zoom=18&lat={latitude.ToString(CultureInfo.InvariantCulture)}&lon={longitude.ToString(CultureInfo.InvariantCulture)}";
        await RequestGate.WaitAsync(cancellationToken);
        try
        {
            var remaining = TimeSpan.FromMilliseconds(1100) - (DateTimeOffset.UtcNow - _lastRequestUtc);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, cancellationToken);
            _lastRequestUtc = DateTimeOffset.UtcNow;
            using var response = await _httpClient.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            if (!document.RootElement.TryGetProperty("lat", out var latValue) || latValue.ValueKind != JsonValueKind.String
                || !document.RootElement.TryGetProperty("lon", out var lonValue) || lonValue.ValueKind != JsonValueKind.String
                || !double.TryParse(latValue.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var resultLatitude)
                || !double.TryParse(lonValue.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var resultLongitude)
                || !VenueLocationPolicy.HasCoordinatePair(resultLatitude, resultLongitude)
                || !VenueLocationPolicy.InPhilippines(resultLatitude, resultLongitude))
                return null;
            var name = document.RootElement.TryGetProperty("display_name", out var title) && title.ValueKind == JsonValueKind.String
                ? title.GetString() : null;
            var country = document.RootElement.TryGetProperty("address", out var address)
                && address.TryGetProperty("country_code", out var countryCode) ? countryCode.GetString() : null;
            var type = document.RootElement.TryGetProperty("addresstype", out var kind)
                && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
            return !string.IsNullOrWhiteSpace(name) && string.Equals(country, "ph", StringComparison.OrdinalIgnoreCase)
                ? new GeocodingResult(name, resultLatitude, resultLongitude, IsPreciseVenueType(type), country) : null;
        }
        finally { RequestGate.Release(); }
    }

    // Search and reverse results need the same conservative venue-level evidence.
    // In particular, a high place rank alone does not make an unknown or street result precise.
    private static bool IsPreciseVenueType(string? type)
        => type?.ToLowerInvariant() is "house" or "building" or "amenity" or "attraction"
            or "leisure" or "tourism" or "shop" or "office" or "historic" or "craft"
            or "healthcare" or "man_made";
}
