using AriesMagicAppointmentSystem.Models;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Computes a provisional allocation from an already closed, fully reviewed competition.
/// This class does not read or mutate SQL and is not an allocation worker. Its caller must
/// acquire all schedule locks in date order, reload the entire frozen component, fixed
/// occupants, calendar blocks and effective date limits, and commit all outcomes atomically.
/// </summary>
public static class PaymentCompetitionAllocationPlanner
{
    public sealed record Decision(int PaymentId, int BookingId, bool Wins, string? Reason);

    public static IReadOnlyList<Decision> Plan(
        PaymentCompetitionPlanner.Component component,
        IReadOnlyDictionary<int, Booking> bookingByPaymentId,
        IReadOnlyCollection<Booking> fixedOccupants,
        IReadOnlySet<DateTime> blockedDates,
        IReadOnlyDictionary<DateTime, int> dailyLimits,
        IVenueDistanceService distance)
    {
        ArgumentNullException.ThrowIfNull(component);
        ArgumentNullException.ThrowIfNull(bookingByPaymentId);
        ArgumentNullException.ThrowIfNull(fixedOccupants);
        ArgumentNullException.ThrowIfNull(blockedDates);
        ArgumentNullException.ThrowIfNull(dailyLimits);
        ArgumentNullException.ThrowIfNull(distance);
        if (!component.ReadyForAllocation || !component.IsFrozen)
            throw new InvalidOperationException("Competition is not ready for allocation.");
        if (blockedDates.Any(d => d != d.Date))
            throw new InvalidOperationException("Calendar block dates must be normalized.");

        var candidates = component.EligibleInPriorityOrder;
        if (candidates.Any(c => c.VerifiedTransactionAtUtc is null || c.Eligibility != PaymentClaimEligibility.Eligible
                || c.Allocation != PaymentClaimAllocation.Pending)
            || candidates.Select(c => c.PaymentId).Distinct().Count() != candidates.Count
            || !component.Claims.Where(c => c.Eligibility == PaymentClaimEligibility.Eligible
                    && c.Allocation == PaymentClaimAllocation.Pending).Select(c => c.PaymentId).Order()
                .SequenceEqual(candidates.Select(c => c.PaymentId).Order())
            || !candidates.SequenceEqual(candidates.OrderBy(c => c.VerifiedTransactionAtUtc)
                .ThenBy(c => c.ReceiptAcceptedAtUtc).ThenBy(c => c.PaymentId)))
            throw new InvalidOperationException("Competition priority evidence is incomplete or unordered.");

        var occupied = fixedOccupants.ToList();
        if (occupied.Any(b => b.Id <= 0 || b.EndTime <= b.StartTime
                || !VenueLocationPolicy.HasCoordinatePair(b.VenueLatitude, b.VenueLongitude)
                || !VenueLocationPolicy.InPhilippines(b.VenueLatitude!.Value, b.VenueLongitude!.Value))
            || occupied.Select(b => b.Id).Distinct().Count() != occupied.Count)
            throw new InvalidOperationException("Fixed schedule snapshot is invalid.");

        var seenBookings = new HashSet<int>();
        var decisions = new List<Decision>();
        foreach (var claim in candidates)
        {
            if (!bookingByPaymentId.TryGetValue(claim.PaymentId, out var booking) || booking.Id <= 0
                || !seenBookings.Add(booking.Id) || occupied.Any(b => b.Id == booking.Id)
                || booking.EndTime <= booking.StartTime || booking.EventDate.Date != booking.StartTime.Date)
                throw new InvalidOperationException("Competition booking snapshot is incomplete or inconsistent.");

            var day = booking.EventDate.Date;
            if (!dailyLimits.TryGetValue(day, out var limit) || !DateBookingCapacity.IsValid(limit))
                throw new InvalidOperationException("An authoritative date capacity is required for each candidate.");
            // An unresolved location is not proof that another payment won. Hold the
            // component for review rather than producing an unsuccessful decision.
            if (!VenueLocationPolicy.CanOpenPayment(booking, distance))
                throw new InvalidOperationException("Competition venue requires review before allocation.");

            string? reason = null;
            if (blockedDates.Contains(day)) reason = "The date is blocked.";
            else if (occupied.Any(b => BookingSchedulePolicy.OverlapsWithBuffer(
                booking.StartTime, booking.EndTime, b.StartTime, b.EndTime))) reason = "The schedule conflicts with a secured booking.";
            else if (occupied.Count(b => b.EventDate.Date == day) >= limit) reason = "The date has reached its booking limit.";
            else reason = BookingSchedulePolicy.InsertionTravelError(booking, occupied, distance);

            var wins = reason is null;
            decisions.Add(new Decision(claim.PaymentId, booking.Id, wins, reason));
            if (wins) occupied.Add(booking);
        }
        return decisions;
    }
}
