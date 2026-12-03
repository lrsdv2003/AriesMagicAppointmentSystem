using AriesMagicAppointmentSystem.Models;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Shared query policy for bookings that reserve the entertainer's schedule.
/// Keep this aligned with the calendar/conflict checks so sequential travel
/// calculations never skip a booking that already holds a slot.
/// </summary>
public static class BookingSchedulePolicy
{
    // This system cancellation means another booking already secured the slot. Its
    // payment remains evidence for refund review, not a second schedule reservation.
    public const string EarlierPaymentSecuredSlotSource = "EarlierPaymentSecuredSlot";
    public static bool OverlapsWithBuffer(DateTime start, DateTime end, DateTime existingStart, DateTime existingEnd) =>
        start < existingEnd.AddHours(BookingRules.TurnaroundHours)
        && end.AddHours(BookingRules.TurnaroundHours) > existingStart;

    // Keep the translatable query equivalent to OverlapsWithBuffer, including midnight crossings.
    public static IQueryable<Booking> Conflicts(IQueryable<Booking> occupied, int? ignoreBookingId,
        DateTime start, DateTime end)
    {
        var earliestEnd = start.AddHours(-BookingRules.TurnaroundHours);
        var latestStart = end.AddHours(BookingRules.TurnaroundHours);
        return occupied.Where(b => b.Id != ignoreBookingId && b.EndTime > earliestEnd && b.StartTime < latestStart);
    }

    // Lock every calendar date touched by the buffered event, in a stable order. Adjacent-day
    // confirmations can otherwise race when an event or its turnaround crosses midnight.
    public static IEnumerable<DateTime> LockDates(Booking booking)
    {
        var first = booking.StartTime.AddHours(-BookingRules.TurnaroundHours).Date;
        var last = booking.EndTime.AddHours(BookingRules.TurnaroundHours).Date;
        var dates = new SortedSet<DateTime> { booking.EventDate.Date };
        for (var date = first; date <= last; date = date.AddDays(1)) dates.Add(date);
        return dates;
    }

    /// <summary>Validate both changed links when inserting a reservation into a same-day route.</summary>
    public static string? InsertionTravelError(Booking candidate, IEnumerable<Booking> occupied,
        IVenueDistanceService distanceService)
    {
        var sameDay = occupied.Where(b => b.Id != candidate.Id && b.EventDate.Date == candidate.EventDate.Date).ToList();
        var previous = sameDay.Where(b => b.StartTime < candidate.StartTime)
            .OrderByDescending(b => b.StartTime).ThenByDescending(b => b.Id).FirstOrDefault();
        var next = sameDay.Where(b => b.StartTime >= candidate.StartTime)
            .OrderBy(b => b.StartTime).ThenBy(b => b.Id).FirstOrDefault();

        static bool Valid(Booking b) => VenueLocationPolicy.HasCoordinatePair(b.VenueLatitude, b.VenueLongitude)
            && VenueLocationPolicy.InPhilippines(b.VenueLatitude!.Value, b.VenueLongitude!.Value);
        if (!Valid(candidate)) return "The booking venue location cannot be verified. Resolve the venue before confirming this schedule.";
        string? LinkError(Booking from, Booking to)
        {
            if (!Valid(from) || !Valid(to)) return "A reserved venue location cannot be verified. Resolve the venue before confirming this schedule.";
            var minutes = distanceService.Calculate(from.VenueLatitude!.Value, from.VenueLongitude!.Value,
                to.VenueLatitude!.Value, to.VenueLongitude!.Value).EstimatedTravelTimeMinutes;
            return minutes <= (to.StartTime - from.EndTime).TotalMinutes ? null
                : "There is not enough estimated travel time between consecutive reserved events. Resolve the schedule before confirmation.";
        }

        return previous is null ? (next is null ? null : LinkError(candidate, next))
            : LinkError(previous, candidate) ?? (next is null ? null : LinkError(candidate, next));
    }

    /// <summary>Check the newly adjacent pair after an occupied booking is removed.</summary>
    public static string? RemovalTravelError(Booking removed, IEnumerable<Booking> occupied,
        IVenueDistanceService distanceService)
    {
        var sameDay = occupied.Where(b => b.Id != removed.Id && b.EventDate.Date == removed.EventDate.Date).ToList();
        var previous = sameDay.Where(b => b.StartTime < removed.StartTime)
            .OrderByDescending(b => b.StartTime).ThenByDescending(b => b.Id).FirstOrDefault();
        var next = sameDay.Where(b => b.StartTime >= removed.StartTime)
            .OrderBy(b => b.StartTime).ThenBy(b => b.Id).FirstOrDefault();
        if (previous == null || next == null) return null;
        if (!VenueLocationPolicy.HasCoordinatePair(previous.VenueLatitude, previous.VenueLongitude)
            || !VenueLocationPolicy.HasCoordinatePair(next.VenueLatitude, next.VenueLongitude)
            || !VenueLocationPolicy.InPhilippines(previous.VenueLatitude!.Value, previous.VenueLongitude!.Value)
            || !VenueLocationPolicy.InPhilippines(next.VenueLatitude!.Value, next.VenueLongitude!.Value))
            return "A neighboring reserved venue cannot be verified. Resolve the route before changing the schedule.";
        var minutes = distanceService.Calculate(previous.VenueLatitude!.Value, previous.VenueLongitude!.Value,
            next.VenueLatitude!.Value, next.VenueLongitude!.Value).EstimatedTravelTimeMinutes;
        return minutes <= (next.StartTime - previous.EndTime).TotalMinutes ? null
            : "Removing this event would leave insufficient travel time between neighboring reservations.";
    }
    public static IQueryable<Booking> PaymentLockedBookings(IQueryable<Payment> payments)
    {
        return payments
            .Where(payment => payment.Status == PaymentStatus.Pending || payment.Status == PaymentStatus.Verified)
            .Where(payment => payment.Booking != null)
            .Select(payment => payment.Booking!)
            .Where(booking => booking.Status != BookingStatus.Cancelled
                || !ReleasedCancellationSources.Contains(booking.CancellationSource));
    }

    internal static readonly string[] ReleasedCancellationSources =
    [
        BookingCancellationPolicy.OwnerCancellationSource,
        BookingCancellationPolicy.StaffCancellationSource,
        BookingCancellationPolicy.StaffReviewCancellationSource,
        BookingCancellationPolicy.ClientCancellationSource,
        EarlierPaymentSecuredSlotSource
    ];

    public static IQueryable<Booking> ScheduleOccupancy(
        IQueryable<Booking> bookings,
        IQueryable<Payment> payments)
    {
        var lockedIds = PaymentLockedBookings(payments).Select(booking => booking.Id);
        return bookings.Where(booking => booking.Status == BookingStatus.Confirmed
            || lockedIds.Contains(booking.Id));
    }

    public static IQueryable<Booking> PreviousReservations(
        IQueryable<Booking> occupiedBookings,
        DateTime eventDate,
        DateTime requestedStart)
    {
        var eventDateOnly = eventDate.Date;
        return occupiedBookings
            .Where(booking => booking.EventDate.Date == eventDateOnly
                && booking.StartTime < requestedStart)
            .OrderByDescending(booking => booking.StartTime)
            .ThenByDescending(booking => booking.Id);
    }
}
