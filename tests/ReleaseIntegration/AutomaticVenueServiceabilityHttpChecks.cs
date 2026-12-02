using System.Globalization;
using System.Text.Json;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Exercises the real authenticated booking endpoints against the isolated SQL and
/// synthetic geocoding fixture already used by ReleaseIntegrationRunner. Never use
/// this suite against an application or production database.
/// </summary>
internal static class AutomaticVenueServiceabilityHttpChecks
{
    public static async Task RunAsync(HttpClient client, ApplicationDbContext db, string token,
        int serviceId, Action<bool, string> check, Action<bool> setProviderFailure)
    {
        var date = DateTime.Today.AddDays(310).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var baseFields = new (string Key, string Value)[]
        {
            ("EventType", "Company Events"), ("Motif", "Blue"), ("PartyTheme", "Fixture"),
            ("EventDate", date), ("StartTime", "10:00"), ("PaxCount", "25"),
            ("ContactPerson", "Isolated Client"), ("ContactNumber", "09123456789"),
            ("ServiceId", serviceId.ToString(CultureInfo.InvariantCulture)),
            ("AcceptTerms", "true"), ("AcceptedTermsVersion", "2026-12-03-v4"),
            ("CustomerConfirmedLocation", "true"), ("VenueSelectionMethod", "Search"),
            // Browser-supplied financial values must never affect server decisions.
            ("FinalPrice", "0.01"), ("TravelFee", "-99999")
        };

        Task<HttpResponseMessage> Post(string path, IEnumerable<(string Key, string Value)> fields)
            => client.PostAsync(path, new FormUrlEncodedContent(fields
                .Select(x => new KeyValuePair<string, string>(x.Key, x.Value))
                .Append(new("__RequestVerificationToken", token))));

        static (string Key, string Value)[] Location(string address, string latitude, string longitude)
            => [("PartyVenue", address), ("VenueLatitude", latitude), ("VenueLongitude", longitude)];

        async Task<JsonDocument> CheckVenue(string address, string latitude, string longitude)
        {
            using var response = await Post("/Bookings/CheckVenueServiceability",
                Location(address, latitude, longitude).Concat(new[]
                {
                    ("EventDate", date), ("StartTime", "10:00"), ("VenueSelectionMethod", "Search")
                }));
            check(response.IsSuccessStatusCode, "Automatic venue check returns a structured result");
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        var initialCount = await db.Bookings.CountAsync();
        using (var precise = await CheckVenue("Fixture venue", "14.58125", "121.1258"))
        {
            var result = precise.RootElement;
            check(result.GetProperty("status").GetString() == "SERVICEABLE"
                && result.GetProperty("isServiceable").GetBoolean()
                && result.GetProperty("distanceKm").GetDouble() == 0d
                && result.GetProperty("travelFee").GetDecimal() == 0m,
                "Verified base venue reports a free serviceable quote");
        }
        using (var outside = await CheckVenue("Wrong fixture venue", "7.58125", "125.1258"))
        {
            var result = outside.RootElement;
            check(result.GetProperty("status").GetString() == "NOT_SERVICEABLE"
                && !result.GetProperty("isServiceable").GetBoolean()
                && result.GetProperty("outsideCoverage").GetBoolean()
                && result.GetProperty("distanceKm").ValueKind == JsonValueKind.Number
                && result.GetProperty("travelFee").ValueKind == JsonValueKind.Null,
                "Verified remote venue reports actual distance and no fee quote");
        }
        using (var paid = await CheckVenue("Paid fixture venue", "14.90000", "121.1258"))
        {
            var result = paid.RootElement;
            check(result.GetProperty("status").GetString() == "SERVICEABLE"
                && result.GetProperty("isServiceable").GetBoolean()
                && result.GetProperty("travelFee").GetDecimal() == 500m
                && !result.GetProperty("requiresManualReview").GetBoolean(),
                "Verified paid-distance venue receives its fixed fee without routine Staff review");
        }
        using (var unknown = await CheckVenue("Mindanao, Northern Mindanao, Philippines", "8.5", "124.6"))
        {
            var result = unknown.RootElement;
            check(result.GetProperty("status").GetString() == "LOCATION_UNVERIFIED"
                && !result.GetProperty("isServiceable").GetBoolean()
                && result.GetProperty("distanceKm").ValueKind == JsonValueKind.Null
                && result.GetProperty("travelFee").ValueKind == JsonValueKind.Null,
                "Unmatched regional address is unverified rather than free or outside coverage");
        }

        foreach (var (address, latitude, longitude, label) in new[]
        {
            ("Wrong fixture venue", "7.58125", "125.1258", "outside coverage"),
            ("Mindanao, Northern Mindanao, Philippines", "8.5", "124.6", "unmatched regional location"),
            ("Fixture venue", "14.9", "121.1258", "tampered coordinates")
        })
        {
            using var response = await Post("/Bookings/SubmitBooking", baseFields.Concat(Location(address, latitude, longitude)));
            check(await db.Bookings.CountAsync() == initialCount,
                $"Direct booking POST cannot persist {label}, even with forged travel fee");
        }

        setProviderFailure(true);
        try
        {
            // Search results are cached for an hour; use a unique query to force a
            // provider call and actually exercise the outage rather than the cache.
            var outageAddress = "Unavailable synthetic venue " + Guid.NewGuid().ToString("N");
            using (var unavailable = await CheckVenue(outageAddress, "14.58125", "121.1258"))
            {
                var result = unavailable.RootElement;
                check(result.GetProperty("status").GetString() == "PROVIDER_UNAVAILABLE"
                    && result.GetProperty("travelFee").ValueKind == JsonValueKind.Null,
                    "Provider outage is distinct from outside coverage or a free quote");
            }
            using var response = await Post("/Bookings/SubmitBooking", baseFields.Concat(Location(outageAddress, "14.58125", "121.1258")));
            check(await db.Bookings.CountAsync() == initialCount,
                "Provider outage prevents direct booking persistence");
        }
        finally
        {
            setProviderFailure(false);
        }

        using (var response = await Post("/Bookings/SubmitBooking",
            baseFields.Concat(Location("Paid fixture venue", "14.90000", "121.1258"))))
        {
            check(await db.Bookings.CountAsync() == initialCount + 1,
                "Verified paid-distance booking is accepted over authenticated HTTP");
            var created = await db.Bookings.AsNoTracking().SingleAsync(b => b.PartyVenue == "Paid fixture venue");
            check(created.BasePrice == 10000m && created.TravelFee == 500m && created.FinalPrice == 10500m,
                "Server includes its fixed travel fee exactly once and ignores forged browser prices");
        }

        // Simulate a corrupt or stale payment-eligible record in this isolated database.
        // The direct upload and replacement endpoints must enforce the venue independently.
        var guarded = await db.Bookings.SingleAsync(b => b.PartyVenue == "Paid fixture venue");
        guarded.Status = BookingStatus.AwaitingDownpayment;
        guarded.IsServiceable = false;
        await db.SaveChangesAsync();
        var proofBytes = await File.ReadAllBytesAsync("tests/ReleaseIntegration/Fixtures/payment.png");
        using (var form = new MultipartFormDataContent())
        {
            foreach (var (key, value) in new[] { ("__RequestVerificationToken",token),
                ("BookingId",guarded.Id.ToString(CultureInfo.InvariantCulture)), ("ExpectedLatestPaymentId","0"),
                ("PaymentOption","Minimum"), ("PaymentMethod","GCash"), ("Amount","2000"), ("AcknowledgesPaymentTerms","true") })
                form.Add(new StringContent(value),key);
            var proof=new ByteArrayContent(proofBytes); proof.Headers.ContentType=new("image/png");
            form.Add(proof,"ProofImage","synthetic.png");
            using var response = await client.PostAsync("/Payments/Upload", form);
            check(response.StatusCode != System.Net.HttpStatusCode.TooManyRequests,
                "Direct payment-proof venue check reached the controller without rate limiting");
            var html = await response.Content.ReadAsStringAsync();
            check(html.Contains("venue must be verified",StringComparison.OrdinalIgnoreCase)
                && !await db.Payments.AnyAsync(p=>p.BookingId==guarded.Id),
                "Direct payment-proof upload cannot bypass a non-serviceable venue");
        }
        var replacement = new Payment { BookingId=guarded.Id, Amount=2000m, PaymentMethod="GCash",
            ProofImagePath="synthetic-proof.png", Status=PaymentStatus.AdditionalEvidenceRequired };
        db.Payments.Add(replacement);
        await db.SaveChangesAsync();
        using (var form = new MultipartFormDataContent())
        {
            form.Add(new StringContent(token),"__RequestVerificationToken");
            var proof=new ByteArrayContent(proofBytes); proof.Headers.ContentType=new("image/png");
            form.Add(proof,"proofImage","synthetic.png");
            using var response = await client.PostAsync($"/Payments/ReplaceProof/{replacement.Id}",form);
            check(response.StatusCode != System.Net.HttpStatusCode.TooManyRequests,
                "Replacement-proof venue check reached the controller without rate limiting");
            check(await db.Payments.AsNoTracking().AnyAsync(p=>p.Id==replacement.Id
                    && p.Status==PaymentStatus.AdditionalEvidenceRequired && p.ProofImagePath=="synthetic-proof.png"),
                "Direct replacement-proof POST cannot bypass a non-serviceable venue");
        }
        replacement.Status=PaymentStatus.Rejected;
        guarded.IsServiceable=true;
        guarded.VenueVerificationStatus=null;
        await db.SaveChangesAsync();
        using (var form = new MultipartFormDataContent())
        {
            foreach (var (key, value) in new[] { ("__RequestVerificationToken",token),
                ("BookingId",guarded.Id.ToString(CultureInfo.InvariantCulture)), ("ExpectedLatestPaymentId",replacement.Id.ToString(CultureInfo.InvariantCulture)),
                ("PaymentOption","Minimum"), ("PaymentMethod","GCash"), ("Amount","2000"), ("AcknowledgesPaymentTerms","true") })
                form.Add(new StringContent(value),key);
            var proof=new ByteArrayContent(proofBytes); proof.Headers.ContentType=new("image/png");
            form.Add(proof,"ProofImage","synthetic.png");
            using var response = await client.PostAsync("/Payments/Upload",form);
            check((await response.Content.ReadAsStringAsync()).Contains("venue must be verified",StringComparison.OrdinalIgnoreCase)
                    && await db.Payments.CountAsync(p=>p.BookingId==guarded.Id)==1,
                "Legacy booking without verification metadata cannot bypass location requirements");
        }
        guarded.Status=BookingStatus.Pending;
        guarded.VenueVerificationStatus=VenueLocationPolicy.CustomerConfirmed;
        await db.SaveChangesAsync();

        // Approximate Quezon City coordinates, used only to reproduce the customer's
        // Jollibee-like scenario; these are not asserted to locate the real establishment.
        const string pinAddress = "Jollibee, Talipapa, Quezon City, Metro Manila, Philippines";
        const string pinLat = "14.69000", pinLon = "121.03500";
        var pinDate = DateTime.Today.AddDays(311).ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        var pinFields = baseFields.Where(x => x.Key is not ("EventDate" or "VenueSelectionMethod" or "CustomerConfirmedLocation"))
            .Concat(Location(pinAddress,pinLat,pinLon)).Concat(new [] {
                ("EventDate",pinDate),("VenueSelectionMethod","MapPin"),("CustomerConfirmedLocation","true")
            }).ToArray();
        async Task<HttpResponseMessage> PinCheck(string latitude,string longitude,bool confirmed)
            => await Post("/Bookings/CheckVenueServiceability", Location(pinAddress,latitude,longitude).Concat(new[] {
                ("EventDate",pinDate),("StartTime","10:00"),("VenueSelectionMethod","MapPin"),
                ("CustomerConfirmedLocation",confirmed ? "true" : "false") }));
        setProviderFailure(true);
        try
        {
            using(var response=await PinCheck(pinLat,pinLon,true))
            {
                check(response.IsSuccessStatusCode,"Confirmed pin still receives a venue result during provider outage");
                using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var location=json.RootElement;
                check(location.GetProperty("isServiceable").GetBoolean()
                    && location.GetProperty("locationVerificationStatus").GetString()=="ClientMapPin"
                    && location.GetProperty("displayName").GetString()==pinAddress
                    && location.GetProperty("latitude").GetDouble()==14.69
                    && location.GetProperty("longitude").GetDouble()==121.035
                    && location.GetProperty("travelFee").GetDecimal()==0m,
                    "Confirmed QC map pin remains serviceable and customer-declared when reverse geocoding is unavailable");
            }
            using(var response=await PinCheck("7.58125","125.1258",true))
            {
                check(response.IsSuccessStatusCode,"Far confirmed pin receives a venue result during provider outage");
                using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                check(json.RootElement.GetProperty("outsideCoverage").GetBoolean()
                    && !json.RootElement.GetProperty("isServiceable").GetBoolean(),
                    "Confirmed far map pin remains outside the service area without provider access");
            }
            var beforePin=await db.Bookings.CountAsync();
            using(var response=await Post("/Bookings/SubmitBooking",pinFields.Select(x=>x.Item1=="CustomerConfirmedLocation"?(x.Item1,"false"):x)))
                check(await db.Bookings.CountAsync()==beforePin,"Unconfirmed map pin cannot create a booking");
            var farFields=pinFields.Select(x=>x.Item1=="VenueLatitude"?(x.Item1,"7.58125")
                :x.Item1=="VenueLongitude"?(x.Item1,"125.1258"):x);
            using(var response=await Post("/Bookings/SubmitBooking",farFields))
                check(await db.Bookings.CountAsync()==beforePin,"Changing the confirmed coordinates to an out-of-area pin cannot reuse the prior quote");
            using(var response=await PinCheck("91","121.035",true))
                check(!response.IsSuccessStatusCode,"Invalid pin latitude is rejected by the server");
            using(var response=await Post("/Bookings/SubmitBooking",pinFields))
                check(await db.Bookings.CountAsync()==beforePin+1,"Confirmed map pin can create a booking during provider outage");
            var stored=await db.Bookings.AsNoTracking().SingleAsync(b=>b.PartyVenue==pinAddress);
            check(stored.VenueLatitude==14.69 && stored.VenueLongitude==121.035
                && stored.VenueVerificationStatus=="ClientMapPin" && stored.TravelFee==0m && stored.FinalPrice==10000m,
                "SQL preserves customer pin and description with server-calculated travel fee and total");
        }
        finally { setProviderFailure(false); }

        using(var response=await PinCheck(pinLat,pinLon,false))
        {
            var allowed=false;
            if(response.IsSuccessStatusCode)
            {
                using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                allowed=json.RootElement.TryGetProperty("isServiceable",out var value) && value.GetBoolean();
            }
            check(!allowed,"Venue checks require explicit confirmation of the current map pin");
        }

        using(var response=await PinCheck("14.70100",pinLon,true))
        {
            check(response.IsSuccessStatusCode,"Confirmed map pin with coarse reverse evidence returns a venue result");
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            check(json.RootElement.GetProperty("isServiceable").GetBoolean()
                && json.RootElement.GetProperty("locationVerificationStatus").GetString()=="ClientMapPin",
                "A coarse road-level reverse result does not reject a confirmed map pin");
        }
    }
}
