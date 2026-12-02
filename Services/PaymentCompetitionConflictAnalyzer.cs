using AriesMagicAppointmentSystem.Models;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Read-only conflict analysis for a prospective claim. This is not registered or
/// used by the payment flow. A caller must supply a complete, unchanged SQL
/// snapshot protected by all relevant transaction-owned schedule locks, including
/// every buffered neighboring date and all claims on the target event date.
/// Incomplete analysis must never be interpreted as an independent claim.
/// </summary>
public static class PaymentCompetitionConflictAnalyzer
{
    public sealed record ClaimBooking(int PaymentId, Booking Booking);
    public enum Outcome { Complete, TargetUnavailable, Indeterminate }
    public sealed record Analysis(Outcome Status, IReadOnlyList<int> ConflictingPaymentIds);

    /// <param name="secured">All protected existing schedule occupants in the locked footprint.</param>
    /// <param name="existingClaims">All other unresolved competition claims in the locked footprint.</param>
    /// <param name="dailyLimit">Effective capacity of the target event date from the same locked snapshot.</param>
    /// <param name="blockedDates">Calendar blocks from the same locked snapshot.</param>
    /// <param name="searchBudget">Maximum search steps; reaching it fails closed.</param>
    public static Analysis Analyze(ClaimBooking target, IEnumerable<ClaimBooking> existingClaims,
        IEnumerable<Booking> secured, int dailyLimit, IEnumerable<DateTime> blockedDates,
        IVenueDistanceService distance, int searchBudget = 100_000)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(existingClaims);
        ArgumentNullException.ThrowIfNull(secured);
        ArgumentNullException.ThrowIfNull(blockedDates);
        ArgumentNullException.ThrowIfNull(distance);
        if (!DateBookingCapacity.IsValid(dailyLimit)) throw new ArgumentOutOfRangeException(nameof(dailyLimit));
        if (searchBudget <= 0) throw new ArgumentOutOfRangeException(nameof(searchBudget));

        var claims = existingClaims.OrderBy(c => c.PaymentId).ToArray();
        var fixedBookings = secured.ToArray();
        var all = claims.Append(target).ToArray();
        if (all.Any(c => c.PaymentId <= 0 || c.Booking == null || c.Booking.Id <= 0
                || c.Booking.EndTime <= c.Booking.StartTime)
            || all.Select(c => c.PaymentId).Distinct().Count() != all.Length
            || all.Select(c => c.Booking.Id).Distinct().Count() != all.Length
            || fixedBookings.Any(b => b.Id <= 0 || b.EndTime <= b.StartTime)
            || fixedBookings.Select(b => b.Id).Distinct().Count() != fixedBookings.Length
            || all.Any(c => fixedBookings.Any(b => b.Id == c.Booking.Id)))
            throw new ArgumentException("The schedule snapshot contains invalid or duplicate evidence.");

        var blocked = blockedDates.Select(d => d.Date).ToHashSet();
        var date = target.Booking.EventDate.Date;
        var protectedCount = fixedBookings.Count(b => b.EventDate.Date == date);
        if (blocked.Contains(date) || protectedCount >= dailyLimit
            || !CanInsert(new[] { target.Booking }, fixedBookings, distance))
            return new Analysis(Outcome.TargetUnavailable, Array.Empty<int>());

        // An unresolved claim with insufficient location evidence cannot safely be
        // discarded from a relevant footprint. Hold rather than guess its route.
        if (claims.Any(c => blocked.Contains(c.Booking.EventDate.Date)
                || !CanInsert(new[] { c.Booking }, fixedBookings, distance)))
            return new Analysis(Outcome.Indeterminate, Array.Empty<int>());

        var conflicts = new HashSet<int>();
        var capacityCandidates = new List<ClaimBooking>();
        foreach (var claim in claims)
        {
            if (!CanInsert(new[] { target.Booking, claim.Booking }, fixedBookings, distance))
                conflicts.Add(claim.PaymentId);
            else if (claim.Booking.EventDate.Date == date)
                capacityCandidates.Add(claim);
        }

        // A daily limit is a higher-order constraint: with two free places,
        // three otherwise compatible claims compete even though every pair fits.
        // Find every feasible set that would exceed capacity by exactly one.
        // Claims that already overlap each other need not compete with an
        // otherwise independent target purely because their raw count is high.
        var companionsNeeded = dailyLimit - protectedCount;
        if (capacityCandidates.Count >= companionsNeeded)
        {
            var selected = new List<ClaimBooking>();
            var steps = 0;
            bool exhausted = false;
            void Search(int next)
            {
                if (exhausted) return;
                if (++steps > searchBudget) { exhausted = true; return; }
                if (selected.Count == companionsNeeded)
                {
                    foreach (var claim in selected) conflicts.Add(claim.PaymentId);
                    return;
                }
                if (capacityCandidates.Count - next < companionsNeeded - selected.Count) return;
                for (var index = next; index < capacityCandidates.Count; index++)
                {
                    if (++steps > searchBudget) { exhausted = true; return; }
                    selected.Add(capacityCandidates[index]);
                    var prospective = selected.Select(c => c.Booking).Prepend(target.Booking).ToArray();
                    if (CanInsert(prospective, fixedBookings, distance)) Search(index + 1);
                    selected.RemoveAt(selected.Count - 1);
                    if (exhausted) return;
                }
            }
            Search(0);
            if (exhausted) return new Analysis(Outcome.Indeterminate, Array.Empty<int>());
        }
        return new Analysis(Outcome.Complete, conflicts.OrderBy(x => x).ToArray());
    }

    private static bool CanInsert(IReadOnlyList<Booking> candidates, IReadOnlyList<Booking> secured,
        IVenueDistanceService distance)
    {
        var all = secured.Concat(candidates).ToArray();
        foreach (var candidate in candidates)
        {
            if (all.Any(other => other.Id != candidate.Id && BookingSchedulePolicy.OverlapsWithBuffer(
                    candidate.StartTime, candidate.EndTime, other.StartTime, other.EndTime))) return false;
            if (BookingSchedulePolicy.InsertionTravelError(candidate, all, distance) != null) return false;
        }
        return true;
    }
}
