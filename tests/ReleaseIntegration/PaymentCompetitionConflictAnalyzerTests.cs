using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using Microsoft.Extensions.Options;

internal static class PaymentCompetitionConflictAnalyzerTests
{
    public static void Run()
    {
        var day = new DateTime(2027, 1, 10);
        Booking Make(int id, double start, double end, double latitude = 14.58125) => new()
        {
            Id = id, EventDate = day, StartTime = day.AddHours(start), EndTime = day.AddHours(end),
            VenueLatitude = latitude, VenueLongitude = 121.1258
        };
        PaymentCompetitionConflictAnalyzer.ClaimBooking Claim(int id, double start, double end, double latitude = 14.58125)
            => new(id, Make(id, start, end, latitude));
        var distance = new VenueDistanceService(Options.Create(new VenueDistanceOptions {
            BaseLatitude = 14.58125, BaseLongitude = 121.1258, EstimatedTravelSpeedKph = 30
        }));
        var target = Claim(1, 9, 10);
        PaymentCompetitionConflictAnalyzer.Analysis Analyze(
            IEnumerable<PaymentCompetitionConflictAnalyzer.ClaimBooking> claims, int limit = 3,
            IEnumerable<Booking>? secured = null, IEnumerable<DateTime>? blocked = null, int budget = 100_000)
            => PaymentCompetitionConflictAnalyzer.Analyze(target, claims, secured ?? Array.Empty<Booking>(),
                limit, blocked ?? Array.Empty<DateTime>(), distance, budget);
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("PAYMENT CONFLICT ANALYSIS FAILED: " + label);
            Console.WriteLine("PASS: " + label);
        }
        var independent = Analyze(new[] { Claim(2, 12, 13), Claim(3, 15, 16) });
        Check(independent.Status == PaymentCompetitionConflictAnalyzer.Outcome.Complete
            && independent.ConflictingPaymentIds.Count == 0,
            "Non-conflicting claims on the same date stay independent when capacity permits");
        var overlap = Analyze(new[] { Claim(2, 9.5, 10.5), Claim(3, 15, 16) });
        Check(overlap.Status == PaymentCompetitionConflictAnalyzer.Outcome.Complete
            && overlap.ConflictingPaymentIds.SequenceEqual(new[] { 2 }),
            "A partially overlapping claim competes without blocking an independent appointment");
        var travel = Analyze(new[] { Claim(2, 11, 12, 15.08125) });
        Check(travel.Status == PaymentCompetitionConflictAnalyzer.Outcome.Complete
            && travel.ConflictingPaymentIds.SequenceEqual(new[] { 2 }),
            "Claims separated by the required buffer still compete when travel time is insufficient");
        var capacity = Analyze(new[] { Claim(2, 12, 13), Claim(3, 15, 16) }, limit: 2);
        Check(capacity.Status == PaymentCompetitionConflictAnalyzer.Outcome.Complete
            && capacity.ConflictingPaymentIds.SequenceEqual(new[] { 2, 3 }),
            "Three otherwise compatible claims compete for two daily places");
        var redundant = Analyze(new[] { Claim(2, 12, 13), Claim(3, 12.5, 13.5) }, limit: 2);
        Check(redundant.Status == PaymentCompetitionConflictAnalyzer.Outcome.Complete
            && redundant.ConflictingPaymentIds.Count == 0,
            "Overlapping competing claims do not create a false daily-capacity conflict with an independent claim");
        var protectedSlot = Analyze(Array.Empty<PaymentCompetitionConflictAnalyzer.ClaimBooking>(),
            limit: 1, secured: new[] { Make(10, 15, 16) });
        Check(protectedSlot.Status == PaymentCompetitionConflictAnalyzer.Outcome.TargetUnavailable,
            "A protected existing booking is never displaced when capacity is full");
        var closed = Analyze(Array.Empty<PaymentCompetitionConflictAnalyzer.ClaimBooking>(), blocked: new[] { day });
        Check(closed.Status == PaymentCompetitionConflictAnalyzer.Outcome.TargetUnavailable,
            "A calendar block prevents admission");
        var unknown = Claim(2, 12, 13); unknown.Booking.VenueLatitude = null;
        Check(Analyze(new[] { unknown }).Status == PaymentCompetitionConflictAnalyzer.Outcome.Indeterminate,
            "Missing route evidence keeps the snapshot unresolved");
        var midnightTarget = new PaymentCompetitionConflictAnalyzer.ClaimBooking(20, new Booking {
            Id = 20, EventDate = day.AddDays(1), StartTime = day.AddDays(1).AddMinutes(30),
            EndTime = day.AddDays(1).AddHours(1.5), VenueLatitude = 14.58125, VenueLongitude = 121.1258
        });
        var previousDay = new PaymentCompetitionConflictAnalyzer.ClaimBooking(21, Make(21, 23, 24));
        var midnight = PaymentCompetitionConflictAnalyzer.Analyze(midnightTarget, new[] { previousDay },
            Array.Empty<Booking>(), 3, Array.Empty<DateTime>(), distance);
        Check(midnight.Status == PaymentCompetitionConflictAnalyzer.Outcome.Complete
            && midnight.ConflictingPaymentIds.SequenceEqual(new[] { 21 }),
            "Turnaround conflicts spanning midnight remain connected across event dates");
        var limited = Analyze(new[] { Claim(2, 12, 13), Claim(3, 15, 16), Claim(4, 18, 19) }, limit: 2, budget: 1);
        Check(limited.Status == PaymentCompetitionConflictAnalyzer.Outcome.Indeterminate
            && limited.ConflictingPaymentIds.Count == 0,
            "A bounded search fails closed instead of returning an incomplete conflict set");
        Console.WriteLine("SUCCESS: payment competition schedule conflict checks passed.");
    }
}
