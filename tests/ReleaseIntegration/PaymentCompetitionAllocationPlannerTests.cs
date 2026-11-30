using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;

internal static class PaymentCompetitionAllocationPlannerTests
{
    private sealed class Distance : IVenueDistanceService
    {
        public bool IsValidCoordinate(double lat, double lon) => true;
        public VenueDistanceResult Calculate(double lat, double lon) => new() { IsServiceable = true };
        public VenueDistanceResult Calculate(double fromLat, double fromLon, double toLat, double toLon) =>
            new() { IsServiceable = true, EstimatedTravelTimeMinutes = Math.Abs(fromLat - toLat) > .2 ? 300 : 10 };
    }

    public static void Run()
    {
        var day = new DateTime(2027, 3, 1);
        var origin = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
        PaymentPriorityClaim Claim(int id, int transaction, int receipt) => new()
        {
            PaymentId = id, Eligibility = PaymentClaimEligibility.Eligible,
            Allocation = PaymentClaimAllocation.Pending, VerifiedTransactionAtUtc = origin.AddMinutes(transaction),
            ReceiptAcceptedAtUtc = origin.AddMinutes(receipt)
        };
        Booking BookingFor(int id, int start, int end, double latitude = 14.58) => new()
        {
            Id = id, EventDate = day, StartTime = day.AddHours(start), EndTime = day.AddHours(end),
            IsServiceable = true, VenueLatitude = latitude, VenueLongitude = 121.12,
            VenueVerificationStatus = VenueLocationPolicy.ClientMapPin,
            TravelFeeStatus = VenueLocationPolicy.Calculated
        };
        PaymentCompetitionPlanner.Component Component(params PaymentPriorityClaim[] claims) => new(
            Array.Empty<PaymentCompetitionWindow>(), claims, origin, true, true, claims);
        var a = Claim(1, 0, 20); var b = Claim(2, 5, 10);
        var c = Claim(3, 8, 15); var d = Claim(4, 9, 16);
        var bookings = new Dictionary<int, Booking> { [1] = BookingFor(1, 9, 10), [2] = BookingFor(2, 9, 11),
            [3] = BookingFor(3, 13, 14), [4] = BookingFor(4, 17, 18) };
        var limits = new Dictionary<DateTime, int> { [day] = 2 };
        var distance = new Distance();
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("PAYMENT ALLOCATION FAILED: " + label);
            Console.WriteLine("PASS: " + label);
        }
        var result = PaymentCompetitionAllocationPlanner.Plan(Component(a, b, c, d), bookings,
            Array.Empty<Booking>(), new HashSet<DateTime>(), limits, distance);
        Check(result.Where(x => x.Wins).Select(x => x.PaymentId).SequenceEqual(new[] { 1, 3 }),
            "Earlier verified payment wins overlapping event, while nonconflicting event fills remaining capacity");
        Check(result.Single(x => x.PaymentId == 4).Reason!.Contains("booking limit"),
            "Higher-order daily capacity excludes a later nonoverlapping claim");

        var far = BookingFor(3, 13, 14, 14.9);
        var travelResult = PaymentCompetitionAllocationPlanner.Plan(Component(a, c),
            new Dictionary<int, Booking> { [1] = bookings[1], [3] = far }, Array.Empty<Booking>(),
            new HashSet<DateTime>(), limits, distance);
        Check(travelResult[0].Wins && !travelResult[1].Wins && travelResult[1].Reason!.Contains("travel time"),
            "Event-to-event travel time can exclude a nonoverlapping later-priority event");

        var confirmed = BookingFor(9, 9, 10); confirmed.Status = BookingStatus.Confirmed;
        var fixedResult = PaymentCompetitionAllocationPlanner.Plan(Component(a), bookings, new[] { confirmed },
            new HashSet<DateTime>(), limits, distance);
        Check(!fixedResult[0].Wins && confirmed.Status == BookingStatus.Confirmed,
            "Previously confirmed reservations remain fixed and unchanged");
        var blocked = PaymentCompetitionAllocationPlanner.Plan(Component(a), bookings, Array.Empty<Booking>(),
            new HashSet<DateTime> { day }, limits, distance);
        Check(!blocked[0].Wins && blocked[0].Reason!.Contains("blocked"), "Calendar block prevents allocation");

        var threw = false;
        try { PaymentCompetitionAllocationPlanner.Plan(Component(b, a), bookings, Array.Empty<Booking>(),
            new HashSet<DateTime>(), limits, distance); }
        catch (InvalidOperationException) { threw = true; }
        Check(threw, "Unordered claims cannot silently allocate in upload or verification order");
        threw = false;
        try { PaymentCompetitionAllocationPlanner.Plan(Component(a), bookings, Array.Empty<Booking>(),
            new HashSet<DateTime>(), new Dictionary<DateTime, int>(), distance); }
        catch (InvalidOperationException) { threw = true; }
        Check(threw, "Missing authoritative date capacity fails closed");
        threw = false;
        try
        {
            var uncertain = BookingFor(1, 9, 10); uncertain.VenueLatitude = null;
            PaymentCompetitionAllocationPlanner.Plan(Component(a), new Dictionary<int, Booking> { [1] = uncertain },
                Array.Empty<Booking>(), new HashSet<DateTime>(), limits, distance);
        }
        catch (InvalidOperationException) { threw = true; }
        Check(threw, "Missing venue evidence holds the allocation instead of marking a payment unsuccessful");
        Console.WriteLine("SUCCESS: allocation planner schedule checks passed.");
    }
}
