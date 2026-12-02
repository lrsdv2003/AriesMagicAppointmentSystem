using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>One advisory schedule evaluation; actual writes still require ordered schedule locks and a serializable transaction.</summary>
public static class ReschedulePolicy
{
    public static bool SameSchedule(Booking a, Booking b) => a.EventDate.Date == b.EventDate.Date
        && a.StartTime == b.StartTime && a.EndTime == b.EndTime;

    public static bool OriginalMatches(RescheduleRequest r, Booking b) => r.OriginalDate?.Date == b.EventDate.Date
        && r.OriginalStartTime == b.StartTime && r.OriginalEndTime == b.EndTime;

    public static bool TrySchedule(Booking b, DateTime date, TimeSpan time, out DateTime start, out DateTime end)
    {
        start = end = default;
        if (time < TimeSpan.Zero || time >= TimeSpan.FromDays(1) || b.EndTime <= b.StartTime) return false;
        // Reject values that could overflow the buffered lock footprint. No new booking horizon is introduced.
        if (date.Year < 1900 || date.Year >= 9999) return false;
        var duration = b.EndTime - b.StartTime;
        if (duration.Ticks > DateTime.MaxValue.Ticks - date.Date.Add(time).Ticks - TimeSpan.FromDays(1).Ticks) return false;
        start = date.Date.Add(time);
        end = start.Add(duration);
        return start != b.StartTime;
    }

    public static Booking Candidate(Booking booking, DateTime start, DateTime end) => new()
    {
        Id = booking.Id, EventDate = start.Date, StartTime = start, EndTime = end,
        VenueLatitude = booking.VenueLatitude, VenueLongitude = booking.VenueLongitude
    };

    public static RescheduleAvailabilityViewModel Unavailable(string state, string message) => new()
    { IsAvailable = false, State = state, Message = message };

    // The three-day notice applies when submitting a request, not retroactively while Staff is reviewing it.
    public static async Task<string?> EligibilityErrorAsync(ApplicationDbContext db, Booking booking, bool newRequest, bool checkPending)
    {
        var now = FeedbackPolicy.BusinessNow;
        if (booking.Status != BookingStatus.Confirmed || booking.IsCompletedLocked || booking.RefundEligible
            || booking.CancelledAtUtc != null || booking.StartTime <= now || booking.EndTime <= booking.StartTime
            || (newRequest && booking.EventDate.Date < now.Date.AddDays(3))
            || !await db.Payments.AsNoTracking().AnyAsync(p => p.BookingId == booking.Id && p.Status == PaymentStatus.Verified))
            return "Only eligible future confirmed bookings with a verified payment may be rescheduled.";
        if (!booking.IsServiceable || !VenueLocationPolicy.CanOpenPayment(booking.TravelFeeStatus))
            return "Resolve the original venue or travel fee review before rescheduling.";
        if (checkPending && await db.RescheduleRequests.AsNoTracking().AnyAsync(r => r.BookingId == booking.Id && r.Status == RescheduleRequestStatus.Pending))
            return "This booking already has a pending reschedule request.";
        if (await ConfirmedBookingChangePolicy.PendingAsync(db, booking.Id) != null)
            return "Resolve the pending booking change before rescheduling.";
        if (await PaymentCompetitionMutationGuard.HasUnallocatedClaimForDisplayAsync(db, booking.Id))
            return "A payment review must finish before rescheduling.";
        return null;
    }

    public static async Task<RescheduleAvailabilityViewModel> CheckAvailabilityAsync(ApplicationDbContext db,
        Booking booking, DateTime start, DateTime end, IVenueDistanceService? distance)
    {
        if (end <= start || start <= FeedbackPolicy.BusinessNow || start == booking.StartTime
            || end - start != booking.EndTime - booking.StartTime)
            return Unavailable("Invalid schedule", "Choose a different future schedule preserving the original booking duration.");
        if (await db.BlockedDates.AsNoTracking().AnyAsync(x => x.Date.Date == start.Date))
            return Unavailable("Blocked", "The requested date is unavailable.");
        var max = await DateBookingCapacity.EffectiveLimitAsync(db, start.Date);
        // Keep the established confirmed-booking capacity rule; pending payment reservations hold time, not a confirmed-count increment.
        var confirmed = await db.Bookings.AsNoTracking().CountAsync(b => b.Id != booking.Id
            && b.Status == BookingStatus.Confirmed && b.EventDate.Date == start.Date);
        if (confirmed >= max) return Unavailable("Daily Limit Reached", "The requested date has reached its booking limit.");
        var occupied = BookingSchedulePolicy.ScheduleOccupancy(db.Bookings.AsNoTracking(), db.Payments.AsNoTracking());
        var conflicts = BookingSchedulePolicy.Conflicts(occupied, booking.Id, start, end);
        if (await conflicts.AnyAsync(b => b.StartTime < end && b.EndTime > start))
            return Unavailable("Schedule Conflict", "The requested time overlaps a reserved event.");
        if (await conflicts.AnyAsync())
            return Unavailable("Turnaround Conflict", "The requested time does not leave the required turnaround buffer.");
        if (distance == null) return Unavailable("Travel check unavailable", "Travel feasibility cannot be checked right now. Please retry or contact Staff.");
        var candidate = Candidate(booking, start, end);
        var oldDate = booking.EventDate.Date; var newDate = start.Date;
        var peers = await occupied.Where(b => b.Id != booking.Id && (b.EventDate.Date == oldDate || b.EventDate.Date == newDate)).ToListAsync();
        var originalDay = peers.Where(b => b.EventDate.Date == oldDate).ToList();
        var previous = originalDay.Where(b => b.StartTime < booking.StartTime).OrderByDescending(b => b.StartTime).ThenByDescending(b => b.Id).FirstOrDefault();
        var next = originalDay.Where(b => b.StartTime >= booking.StartTime).OrderBy(b => b.StartTime).ThenBy(b => b.Id).FirstOrDefault();
        var remainsBetween = oldDate == newDate && previous != null && next != null && start > previous.StartTime && start < next.StartTime;
        var removal = remainsBetween ? null : BookingSchedulePolicy.RemovalTravelError(booking, originalDay, distance);
        var insertion = BookingSchedulePolicy.InsertionTravelError(candidate, peers, distance);
        if (removal != null || insertion != null)
            return Unavailable("Travel Conflict", "Travel feasibility could not be confirmed for the proposed schedule. Choose another time or contact Staff.");
        return new() { IsAvailable = true, State = "Available", Message = "Currently available. Staff must recheck before approval; your original schedule remains reserved." };
    }
}
