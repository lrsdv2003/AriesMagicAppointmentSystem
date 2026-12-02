using AriesMagicAppointmentSystem.Services;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Caching.Memory;
using System.Net;
using System.Text;
using System.Text.Json;

internal static class MapPinReverseVerificationTests
{
    private sealed class ReverseHandler : HttpMessageHandler
    {
        public string Json { get; set; } = "{}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json, Encoding.UTF8, "application/json") });
    }

    private sealed class FakeGeocoder : IGeocodingService
    {
        public GeocodingResult? Result { get; set; }
        public Exception? Error { get; set; }
        public double Latitude { get; private set; }
        public double Longitude { get; private set; }
        public bool SupportsAutocomplete => false;
        public string ProviderName => "Fixture";
        public string AttributionText => "Fixture";
        public string AttributionUrl => "https://example.test";
        public Task<IReadOnlyList<GeocodingResult>> SearchAsync(string query, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GeocodingResult>>(Array.Empty<GeocodingResult>());
        public Task<GeocodingResult?> ReverseAsync(double latitude, double longitude, CancellationToken cancellationToken = default)
        {
            Latitude = latitude;
            Longitude = longitude;
            return Error == null ? Task.FromResult(Result) : Task.FromException<GeocodingResult?>(Error);
        }
    }

    public static async Task RunAsync()
    {
        var count = 0;
        void Check(bool value, string name)
        {
            if (!value) throw new Exception("MAP PIN FAILED: " + name);
            Console.WriteLine("PASS: " + name);
            count++;
        }
        var distance = new VenueDistanceService(Options.Create(new VenueDistanceOptions
        {
            BaseLatitude = 14.58125, BaseLongitude = 121.1258
        }));
        const double latitude = 14.58125, longitude = 121.1258;
        var geocoder = new FakeGeocoder { Result = new("Nearby fixture", latitude + 0.001, longitude, true, "ph") };
        async Task<bool> Verify() => await MapPinReverseVerification.IsConsistentAsync(geocoder, distance, latitude, longitude);
        Check(await Verify() && geocoder.Latitude == latitude && geocoder.Longitude == longitude,
            "Nearby provider evidence is checked against the exact submitted pin");
        var verifiedAddress = await MapPinReverseVerification.FindConsistentAsync(geocoder, distance, latitude, longitude);
        Check(verifiedAddress?.DisplayName == "Nearby fixture"
            && MapPinReverseVerification.ConfirmedPinPrefix + verifiedAddress.DisplayName == "Confirmed map pin near Nearby fixture",
            "Verified pin exposes the nearby provider address without claiming an exact venue address");
        geocoder.Result = new(new string('x', 500), latitude, longitude, true, "ph");
        Check(!await Verify(), "An oversized provider address cannot exceed the booking address field");
        geocoder.Result = new("Distant fixture", latitude + 0.1, longitude, true, "ph");
        Check(!await Verify(), "Distant reverse result requires staff review");
        geocoder.Result = new("Coarse area", latitude, longitude, false, "ph");
        Check(!await Verify(), "Coarse reverse result requires staff review");
        geocoder.Result = new("Invalid coordinates", double.NaN, longitude, true, "ph");
        Check(!await Verify(), "Invalid reverse coordinates require staff review");
        geocoder.Result = new("Wrong country", latitude, longitude, true, "us");
        Check(!await Verify(), "Wrong-country reverse result requires staff review");
        geocoder.Result = null;
        Check(!await Verify(), "Empty reverse response requires staff review");
        foreach (var error in new Exception[] { new HttpRequestException(), new TaskCanceledException(), new JsonException(), new InvalidOperationException(), new FormatException() })
        {
            geocoder.Error = error;
            Check(!await Verify(), $"{error.GetType().Name} requires staff review without propagating provider details");
        }
        var handler = new ReverseHandler { Json = """{"lat":"14.68125","lon":"121.1258","display_name":"Distant fixture","addresstype":"house","address":{"country_code":"ph"}}""" };
        using var http = new HttpClient(handler);
        var nominatim = new NominatimGeocodingService(http);
        var reverse = await nominatim.ReverseAsync(latitude, longitude);
        Check(reverse?.Latitude == 14.68125 && reverse.Longitude == longitude,
            "Nominatim exposes its actual returned coordinates as evidence, not the submitted coordinates");
        Check(!await MapPinReverseVerification.IsConsistentAsync(nominatim, distance, latitude, longitude),
            "Distant Nominatim response cannot validate the selected pin");
        handler.Json = """{"lat":"invalid","lon":"121.1258","display_name":"Fixture","address":{"country_code":"ph"}}""";
        Check(await nominatim.ReverseAsync(latitude, longitude) == null,
            "Malformed Nominatim coordinates yield no reverse evidence");
        foreach (var (type, expected) in new[] { ("house", true), ("amenity", true), ("city", false),
                     ("island", false), ("road", false), ("unknown", false), ("", false) })
        {
            handler.Json = JsonSerializer.Serialize(new { lat = "14.58125", lon = "121.1258",
                display_name = "Nearby fixture", addresstype = type, place_rank = 30,
                address = new { country_code = "ph" } });
            var result = await nominatim.ReverseAsync(latitude, longitude);
            Check(result != null && result.IsPrecise == expected,
                $"Nominatim reverse requires venue-level type even with high place rank: '{type}'");
        }

        var geoHandler = new ReverseHandler { Json = """
            {"results":[
              {"lat":14.58125,"lon":121.1258,"formatted":"Building, PH","country_code":"ph","result_type":"building"},
              {"lat":14.58125,"lon":121.1258,"formatted":"Amenity, PH","country_code":"ph","result_type":"amenity"},
              {"lat":14.58125,"lon":121.1258,"formatted":"Island, PH","country_code":"ph","result_type":"island"},
              {"lat":14.58125,"lon":121.1258,"formatted":"Region, PH","country_code":"ph","result_type":"region"},
              {"lat":14.58125,"lon":121.1258,"formatted":"Unknown, PH","country_code":"ph","result_type":"unknown"},
              {"lat":14.58125,"lon":121.1258,"formatted":"Missing type, PH","country_code":"ph"}
            ]}
            """ };
        using var geoHttp = new HttpClient(geoHandler);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var geoapify = new GeoapifyGeocodingService(geoHttp, cache, Options.Create(new GeoapifyOptions { ApiKey = "synthetic" }));
        var results = await geoapify.SearchAsync("Synthetic fixture");
        Check(results.Count == 6 && results[0].IsPrecise && results[1].IsPrecise
            && results.Skip(2).All(x => !x.IsPrecise),
            "Geoapify search rejects broad, unknown and missing result types");
        foreach (var (type, expected) in new[] { ("building", true), ("amenity", true),
                     ("city", false), ("island", false), ("unknown", false), ("", false) })
        {
            geoHandler.Json = JsonSerializer.Serialize(new { results = new[] { new { lat = latitude,
                lon = longitude, formatted = "Nearby fixture", country_code = "ph", result_type = type } } });
            // Distinct input avoids the provider's reverse-result cache masking a test case.
            var result = await geoapify.ReverseAsync(latitude + Array.IndexOf(new[]
                { "building", "amenity", "city", "island", "unknown", "" }, type) * 0.00001, longitude);
            Check(result != null && result.IsPrecise == expected,
                $"Geoapify reverse requires a known venue-level result type: '{type}'");
        }
        Console.WriteLine($"SUCCESS: {count} mocked map-pin verification checks passed.");
    }
}
