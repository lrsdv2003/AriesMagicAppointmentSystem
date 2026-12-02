using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using Microsoft.Extensions.Options;

internal static class SchedulingIntegrityTests
{
    public static void Run()
    {
        var checks = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("SCHEDULE FAILED: " + label);
            Console.WriteLine("PASS: " + label); checks++;
        }
        var day = new DateTime(2027, 1, 10);
        Booking Make(int id, int start, int end, string status, double? latitude = 14.58125) => new()
        {
            Id = id, EventDate = day, StartTime = day.AddHours(start), EndTime = day.AddHours(end),
            Status = status, VenueLatitude = latitude, VenueLongitude = latitude.HasValue ? 121.1258 : null
        };
        var confirmed = Make(1, 9, 10, BookingStatus.Confirmed);
        var locked = Make(2, 12, 13, BookingStatus.AwaitingVerification);
        var pending = Make(3, 15, 16, BookingStatus.Pending);
        var cancelled = Make(4, 18, 19, BookingStatus.Cancelled);
        cancelled.CancellationSource = BookingCancellationPolicy.OwnerCancellationSource;
        var bookings = new[] { confirmed, locked, pending, cancelled }.AsQueryable();
        var payments = new[] { new Payment { Booking = locked, Status = PaymentStatus.Pending },
            new Payment { Booking = cancelled, Status = PaymentStatus.Verified } }.AsQueryable();
        var occupancy = BookingSchedulePolicy.ScheduleOccupancy(bookings, payments).ToArray();
        Check(occupancy.Select(b => b.Id).SequenceEqual(new[] { 1, 2 }), "Confirmed without payment and payment-locked bookings occupy; pending and owner-cancelled do not");
        Check(BookingSchedulePolicy.Conflicts(occupancy.AsQueryable(), 1, day.AddHours(9), day.AddHours(10)).Count() == 0,
            "Conflict query excludes current booking");
        bool Conflict(DateTime start, DateTime end) => BookingSchedulePolicy.Conflicts(new[] { confirmed }.AsQueryable(), null, start, end).Any();
        Check(Conflict(day.AddHours(9.5), day.AddHours(10.5)), "Actual overlap is rejected");
        Check(Conflict(day.AddHours(10.5), day.AddHours(11.5)), "Less than one hour after existing is rejected");
        Check(!Conflict(day.AddHours(11), day.AddHours(12)) && !Conflict(day.AddHours(12), day.AddHours(13)), "Exactly one hour or more after existing is allowed");
        Check(Conflict(day.AddHours(7.5), day.AddHours(8.5)), "Less than one hour before existing is rejected");
        Check(!Conflict(day.AddHours(7), day.AddHours(8)) && !Conflict(day.AddHours(6), day.AddHours(7)), "Exactly one hour or more before existing is allowed");
        var midnight = Make(5, 23, 24, BookingStatus.Confirmed);
        Check(BookingSchedulePolicy.Conflicts(new[] { midnight }.AsQueryable(), null, day.AddDays(1).AddMinutes(30), day.AddDays(1).AddHours(2)).Any()
            && !BookingSchedulePolicy.Conflicts(new[] { midnight }.AsQueryable(), null, day.AddDays(1).AddHours(1), day.AddDays(1).AddHours(2)).Any(),
            "Buffer crosses midnight and allows exactly one hour");
        Check(BookingSchedulePolicy.LockDates(midnight).SequenceEqual(new[] { day, day.AddDays(1) }), "Overnight buffered lock dates are ordered");
        var distance = new VenueDistanceService(Options.Create(new VenueDistanceOptions { BaseLatitude = 14.58125, BaseLongitude = 121.1258, EstimatedTravelSpeedKph = 30 }));
        var candidate = Make(10, 14, 15, BookingStatus.AwaitingVerification, 15.08125);
        var next = Make(11, 16, 17, BookingStatus.Confirmed);
        Check(BookingSchedulePolicy.InsertionTravelError(candidate, Array.Empty<Booking>(), distance) is null, "First booking has no predecessor gap to validate");
        Check(BookingSchedulePolicy.InsertionTravelError(candidate, new[] { confirmed }, distance) is null, "Current predecessor is recalculated for a feasible route");
        Check(BookingSchedulePolicy.InsertionTravelError(candidate, new[] { confirmed, next }, distance) is not null,
            "Insertion is rejected when it makes the succeeding reserved route infeasible");
        var missing = Make(12, 12, 13, BookingStatus.Confirmed, null);
        Check(BookingSchedulePolicy.InsertionTravelError(candidate, new[] { missing }, distance) is not null,
            "Missing predecessor coordinates fail closed");
        candidate.VenueLatitude = null;
        Check(BookingSchedulePolicy.InsertionTravelError(candidate, Array.Empty<Booking>(), distance) is not null,
            "Missing target coordinates fail closed even without a predecessor");
        var removed = Make(20, 12, 13, BookingStatus.Confirmed);
        var following = Make(21, 16, 17, BookingStatus.Confirmed);
        Check(BookingSchedulePolicy.RemovalTravelError(removed, new[] { confirmed, removed, following }, distance) is null,
            "Removing a reservation preserves a feasible neighboring route");
        var unknownFollowing = Make(22, 16, 17, BookingStatus.Confirmed, null);
        Check(BookingSchedulePolicy.RemovalTravelError(removed, new[] { confirmed, removed, unknownFollowing }, distance) is not null,
            "Removing a reservation fails closed when a newly adjacent venue is unknown");
        Console.WriteLine($"SUCCESS: {checks} in-memory scheduling integrity checks passed.");
    }
}
