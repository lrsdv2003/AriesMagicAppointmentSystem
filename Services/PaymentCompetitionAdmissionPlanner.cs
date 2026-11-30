using AriesMagicAppointmentSystem.Models;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Pure admission decision; this class is not an admission transaction and is not
/// registered in the application. Before calling it, a future caller must acquire
/// all relevant transaction-owned schedule-date locks in ascending order, re-read a
/// consistent snapshot, and identify EVERY window affected by overlap, travel or
/// binding daily capacity. If the lock footprint changes it must roll back and retry.
/// Receipt evidence, membership and the window must commit in the same transaction.
/// </summary>
public static class PaymentCompetitionAdmissionPlanner
{
    public enum Outcome { OpenWindow, JoinWindows, PaymentResolution }
    public sealed record Decision(Outcome Action, IReadOnlyList<Guid> WindowIds);

    /// <param name="acceptedAtUtc">Authoritative server acceptance time taken under the locks.</param>
    /// <param name="conflictingWindowIds">Complete conflict set established by the caller, including fixed and already closed windows.</param>
    public static Decision Decide(DateTime acceptedAtUtc, IEnumerable<Guid> conflictingWindowIds,
        IEnumerable<PaymentCompetitionWindow> windows, IEnumerable<PaymentPriorityClaim> claims,
        IEnumerable<PaymentCompetitionMember> memberships)
    {
        ArgumentNullException.ThrowIfNull(conflictingWindowIds);
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(memberships);
        var hits = conflictingWindowIds.Distinct().OrderBy(id => id).ToList();
        if (hits.Count == 0) return new Decision(Outcome.OpenWindow, Array.Empty<Guid>());
        var windowSnapshot = windows.ToList();
        var claimSnapshot = claims.ToList();
        var membershipSnapshot = memberships.ToList();
        var index = windowSnapshot.ToDictionary(w => w.Id);
        foreach (var id in hits)
        {
            if (!index.TryGetValue(id, out var window))
                throw new InvalidOperationException("A conflicting window is missing from the locked snapshot.");
            if (acceptedAtUtc < window.OpenedAtUtc)
                throw new InvalidOperationException("Receipt acceptance predates a conflicting window.");
            var component = PaymentCompetitionPlanner.Analyze(id, windowSnapshot, claimSnapshot,
                membershipSnapshot, acceptedAtUtc);
            if (component.IsFrozen || component.Windows.Any(w => w.State != PaymentCompetitionState.Open))
                return new Decision(Outcome.PaymentResolution, Array.Empty<Guid>());
        }
        return new Decision(Outcome.JoinWindows, hits);
    }
}
