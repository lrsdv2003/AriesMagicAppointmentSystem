using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using System.Net;
using System.Text;

internal static class LocationUpgradeTests
{
    private sealed class FakeMapHandler : HttpMessageHandler
    {
        public int Calls {get;private set;}
        public bool Fail {get;set;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Calls++;
            var uri=request.RequestUri!.ToString();
            if (!uri.Contains("countrycodes=ph") || !uri.Contains("limit=8"))
                throw new Exception("Search must preserve Philippine bias and bounded result limit.");
            if (Fail)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            const string sample = """
                [
                  {"lat":"14.6510","lon":"121.0500","display_name":"Quezon Memorial Circle, Quezon City",
                   "addresstype":"attraction","place_rank":30},
                  {"lat":"16.4110","lon":"120.5950","display_name":"Baguio City, Benguet",
                   "addresstype":"city","place_rank":16},
                  {"lat":"10.1230","lon":"119.8450","display_name":"Rural Palawan Barangay",
                   "addresstype":"village","place_rank":18},
                  {"lat":"10.1230","lon":"119.8450","display_name":"Broad island",
                   "addresstype":"island","place_rank":30},
                  {"lat":"10.1230","lon":"119.8450","display_name":"Unknown type",
                   "addresstype":"unknown","place_rank":30},
                  {"lat":"10.1230","lon":"119.8450","display_name":"Missing type","place_rank":30},
                  {"lat":"50.0000","lon":"121.0500","display_name":"Outside PH",
                   "addresstype":"house","place_rank":30}
                ]
                """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content=new StringContent(sample,Encoding.UTF8,"application/json")
            });
        }
    }

    public static async Task RunAsync()
    {
        var checkedCount=0;
        void Check(bool assertion,string name)
        {
            if(!assertion)throw new Exception("LOCATION FAILED: "+name);
            Console.WriteLine("PASS: "+name);checkedCount++;
        }
        // Fixed travel-fee policy: calculate from the configured base and use ceiling brackets.
        var distanceService = new VenueDistanceService(Microsoft.Extensions.Options.Options.Create(new VenueDistanceOptions
        {
            BaseLocationName = "STI College Ortigas-Cainta",
            BaseLatitude = 14.58125,
            BaseLongitude = 121.1258,
            FreeServiceMaximumKm = 25,
            FirstManualReviewMaximumKm = 50,
            SecondManualReviewMaximumKm = 70,
            ThirdManualReviewMaximumKm = 99,
            NotServiceableFromKm = 100,
            EstimatedTravelSpeedKph = 30
        }));
        double LatitudeAtDistance(double km) => 14.58125 + km / 6371.0088 * 180d / Math.PI;
        void AssertBracket(double km, decimal fee, bool serviceable, bool manualReview, string zone)
        {
            var quote = distanceService.Calculate(LatitudeAtDistance(km), 121.1258);
            Check(quote.TravelFee == fee && quote.IsServiceable == serviceable
                && quote.RequiresManualReview == manualReview && quote.ServiceZone == zone,
                $"Fixed venue fee bracket at {km:0.##} km");
        }
        AssertBracket(25d, 0m, true, false, "Zone A");
        AssertBracket(25.01d, 500m, true, false, "Zone B");
        AssertBracket(50.01d, 700m, true, false, "Zone C");
        AssertBracket(70.01d, 1000m, true, false, "Zone C - Extended");
        AssertBracket(99d, 1000m, true, false, "Zone C - Extended");
        AssertBracket(99.01d, 0m, false, false, "Zone D");
        Check(!distanceService.IsValidCoordinate(double.NaN, 121.1258)
            && !distanceService.IsValidCoordinate(14.58125, double.PositiveInfinity),
            "Distance service rejects non-finite coordinates");
        // Schedule travel must use the same reservation definition as availability checks.
        var scheduleDate = new DateTime(2026, 12, 2);
        Booking MakeBooking(int id, int startHour, int endHour, string status, string venue,
            DateTime? date = null, string? cancellationSource = null)
        {
            var day = (date ?? scheduleDate).Date;
            return new Booking
            {
                Id = id,
                EventDate = day,
                StartTime = day.AddHours(startHour),
                EndTime = day.AddHours(endHour),
                Status = status,
                PartyVenue = venue,
                CancellationSource = cancellationSource
            };
        }

        var bookingA = MakeBooking(7101, 9, 10, BookingStatus.Confirmed, "Venue A");
        var bookingB = MakeBooking(7102, 11, 12, BookingStatus.AwaitingDownpayment, "Venue B");
        var bookingC = MakeBooking(7103, 13, 14, BookingStatus.AwaitingVerification, "Venue C");
        var unreservedPending = MakeBooking(7104, 15, 16, BookingStatus.Pending, "Unreserved request");
        var ownerCancelled = MakeBooking(7105, 16, 17, BookingStatus.Cancelled, "Owner-cancelled venue",
            cancellationSource: BookingCancellationPolicy.OwnerCancellationSource);
        var previousDayBooking = MakeBooking(7106, 20, 21, BookingStatus.Confirmed, "Previous day venue",
            scheduleDate.AddDays(-1));

        var scheduleBookings = new[]
        {
            bookingA, bookingB, bookingC, unreservedPending, ownerCancelled, previousDayBooking
        }.AsQueryable();
        var schedulePayments = new[]
        {
            new Payment { Booking = bookingB, Status = PaymentStatus.Pending },
            new Payment { Booking = bookingC, Status = PaymentStatus.Verified },
            new Payment { Booking = ownerCancelled, Status = PaymentStatus.Verified }
        }.AsQueryable();

        var occupiedBookings = BookingSchedulePolicy.ScheduleOccupancy(scheduleBookings, schedulePayments).ToList();
        Check(occupiedBookings.Any(b => b.Id == bookingA.Id)
            && occupiedBookings.Any(b => b.Id == bookingB.Id)
            && occupiedBookings.Any(b => b.Id == bookingC.Id)
            && !occupiedBookings.Any(b => b.Id == unreservedPending.Id)
            && !occupiedBookings.Any(b => b.Id == ownerCancelled.Id),
            "Schedule occupancy includes confirmed and payment-locked reservations, but excludes unreserved pending and Owner-cancelled bookings");

        Booking? PreviousAt(int hour) => BookingSchedulePolicy.PreviousReservations(
            occupiedBookings.AsQueryable(), scheduleDate, scheduleDate.AddHours(hour)).FirstOrDefault();

        Check(PreviousAt(9) is null,
            "First booking has no same-day predecessor and uses the configured business base");
        Check(PreviousAt(11)?.Id == bookingA.Id,
            "Second booking uses the first booking's venue as its travel starting point");
        Check(PreviousAt(13)?.Id == bookingB.Id,
            "Third booking uses the second payment-locked booking's venue as its travel starting point");
        Check(PreviousAt(18)?.Id == bookingC.Id,
            "Next booking uses the latest reserved venue and ignores unreserved requests and other dates");
        Check(VenueLocationPolicy.IsMethod("Search")&&VenueLocationPolicy.IsMethod("MapPin")
            &&VenueLocationPolicy.IsMethod("Manual")&&!VenueLocationPolicy.IsMethod("Unknown"),
            "Only three recognized location methods");
        Check(VenueLocationPolicy.SufficientManualAddress("Unit 4 Oak St.","San Isidro","Antipolo","Rizal"),
            "Detailed subdivision, barangay and city in Rizal accepted");
        Check(VenueLocationPolicy.SufficientManualAddress(null,"San Pedro","Banaue","Ifugao"),
            "Provincial barangay without street number remains valid");
        Check(!VenueLocationPolicy.SufficientManualAddress("House 4",null,null,"Metro Manila"),
            "Missing city cannot silently pass manual-address validation");
        Check(!VenueLocationPolicy.SufficientManualAddress(null,null,"Quezon City","Metro Manila"),
            "City-only approximate address does not qualify for manual review");
        Check(VenueLocationPolicy.FormatManualAddress("Unit 4 Oak St.","San Isidro","Antipolo","Rizal","1870","Aries Hall")
            .Contains("Brgy. San Isidro"),"Manual venue preserves complete structured address");
        Check(!VenueLocationPolicy.HasCoordinatePair(null,121.03) &&
            !VenueLocationPolicy.HasCoordinatePair(0,0) && !VenueLocationPolicy.HasCoordinatePair(double.NaN,121),
            "Incomplete, default and malformed coordinates are rejected");
        Check(VenueLocationPolicy.InPhilippines(14.65,121.05) &&
            VenueLocationPolicy.InPhilippines(10.12,119.84) &&
            !VenueLocationPolicy.InPhilippines(50,121),
            "Metro Manila and provincial coordinates supported without a Manila-only radius");
        Check(!VenueLocationPolicy.CanOpenPayment(VenueLocationPolicy.PendingReview) &&
            !VenueLocationPolicy.CanOpenPayment(VenueLocationPolicy.AwaitingCustomerAcceptance) &&
            VenueLocationPolicy.CanOpenPayment(VenueLocationPolicy.Accepted) &&
            VenueLocationPolicy.CanOpenPayment(VenueLocationPolicy.Calculated),
            "Manual location and revised quotes cannot unlock payment before acceptance");
        Check(VenueLocationPolicy.CanOpenPayment(null),
            "Legacy existing booking price state retained without automatic conversion");

        var handler=new FakeMapHandler();
        using var http=new HttpClient(handler);
        var service=new NominatimGeocodingService(http);
        var query="Quezon Memorial Circle, Diliman, Quezon City "+Guid.NewGuid().ToString("N");
        var list=await service.SearchAsync(query);
        Check(list.Count==6 && list[0].IsPrecise && list.Skip(1).All(x => !x.IsPrecise),
            "Well-known venue is precise; broad and unknown results remain unverified even with a high rank");
        var cached=await service.SearchAsync(query);
        Check(cached.Count==list.Count && handler.Calls==1,"Repeated search reuses cached result without new API request");
        handler.Fail=true;
        try
        {
            await service.SearchAsync("Synthetic missing location "+Guid.NewGuid().ToString("N"));
            throw new Exception("Service outage should be reported");
        }
        catch(HttpRequestException)
        {
            Check(true,"Provider HTTP outage is propagated for safe review fallback");
        }
        await MapPinReverseVerificationTests.RunAsync();
        Console.WriteLine("SUCCESS: "+checkedCount+" independent location policy/search checks passed.");
    }
}
