using AriesMagicAppointmentSystem.Models;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Read-only analysis of a persisted competition membership graph. This does not
/// admit claims, acquire schedule locks, determine conflicts, or allocate bookings.
/// Callers must take a consistent SQL snapshot under all applicable schedule locks.
/// </summary>
public static class PaymentCompetitionPlanner
{
    public sealed record Component(
        IReadOnlyList<PaymentCompetitionWindow> Windows,
        IReadOnlyList<PaymentPriorityClaim> Claims,
        DateTime FreezeAtUtc,
        bool IsFrozen,
        bool ReadyForAllocation,
        IReadOnlyList<PaymentPriorityClaim> EligibleInPriorityOrder);

    /// <summary>
    /// Reconstruct a connected component using persisted, immutable memberships.
    /// It fails closed if the graph could have been extended after its first cutoff.
    /// Timestamps are UTC values, including values materialized by SQL as Unspecified.
    /// </summary>
    public static Component Analyze(Guid windowId, IEnumerable<PaymentCompetitionWindow> windows,
        IEnumerable<PaymentPriorityClaim> claims, IEnumerable<PaymentCompetitionMember> memberships,
        DateTime nowUtc, IReadOnlyDictionary<int, DateTime>? bookingDeadlinesByPaymentId = null)
    {
        ArgumentNullException.ThrowIfNull(windows);
        ArgumentNullException.ThrowIfNull(claims);
        ArgumentNullException.ThrowIfNull(memberships);
        var byWindow = windows.ToDictionary(w => w.Id);
        var byClaim = claims.ToDictionary(c => c.PaymentId);
        var edges = memberships.ToList();
        if (!byWindow.ContainsKey(windowId)) throw new ArgumentException("Unknown competition window.", nameof(windowId));
        if (edges.GroupBy(e => (e.WindowId, e.PaymentId)).Any(g => g.Count() != 1))
            throw new InvalidOperationException("Duplicate competition membership.");

        var windowIds = new HashSet<Guid> { windowId };
        var paymentIds = new HashSet<int>();
        bool changed;
        do
        {
            changed = false;
            foreach (var edge in edges)
            {
                if (windowIds.Contains(edge.WindowId)) changed |= paymentIds.Add(edge.PaymentId);
                if (paymentIds.Contains(edge.PaymentId)) changed |= windowIds.Add(edge.WindowId);
            }
        } while (changed);

        if (windowIds.Any(id => !byWindow.ContainsKey(id)) || paymentIds.Any(id => !byClaim.ContainsKey(id)))
            throw new InvalidOperationException("Competition membership refers to missing evidence.");
        var componentWindows = windowIds.Select(id => byWindow[id]).OrderBy(w => w.Id).ToList();
        var componentClaims = paymentIds.Select(id => byClaim[id]).OrderBy(c => c.PaymentId).ToList();
        var componentEdges = edges.Where(e => windowIds.Contains(e.WindowId)).ToList();
        if (componentWindows.Any(w => w.ClosesAtUtc <= w.OpenedAtUtc || w.OpenedAtUtc > nowUtc))
            throw new InvalidOperationException("Competition window has invalid timestamps.");
        var firstClose = componentWindows.Min(w => w.ClosesAtUtc);
        foreach (var window in componentWindows)
        {
            if (!componentEdges.Any(e => e.WindowId == window.Id && e.PaymentId == window.SeedPaymentId
                    && e.JoinedAtUtc == window.OpenedAtUtc))
                throw new InvalidOperationException("Competition window has no valid seed membership.");
        }
        foreach (var edge in componentEdges)
        {
            var window = byWindow[edge.WindowId];
            var claim = byClaim[edge.PaymentId];
            if (claim.PaymentId <= 0 || edge.JoinedAtUtc != claim.ReceiptAcceptedAtUtc
                || edge.JoinedAtUtc < window.OpenedAtUtc || edge.JoinedAtUtc >= window.ClosesAtUtc
                || edge.JoinedAtUtc >= firstClose || edge.JoinedAtUtc > nowUtc)
                throw new InvalidOperationException("Competition contains an invalid or post-freeze membership.");
        }

        var frozen = nowUtc >= firstClose;
        var closed = componentWindows.All(w => nowUtc >= w.ClosesAtUtc);
        var reviewComplete = componentClaims.All(c => ReviewIsResolved(c, nowUtc, bookingDeadlinesByPaymentId));
        var eligible = componentClaims.Where(c => closed && reviewComplete && c.Eligibility == PaymentClaimEligibility.Eligible
                && c.Allocation == PaymentClaimAllocation.Pending)
            .OrderBy(c => c.VerifiedTransactionAtUtc)
            .ThenBy(c => c.ReceiptAcceptedAtUtc)
            .ThenBy(c => c.PaymentId).ToList();
        return new Component(componentWindows, componentClaims, firstClose, frozen,
            closed && reviewComplete, eligible);
    }

    private static bool ReviewIsResolved(PaymentPriorityClaim claim, DateTime nowUtc,
        IReadOnlyDictionary<int, DateTime>? bookingDeadlinesByPaymentId)
    {
        if (claim.Allocation != PaymentClaimAllocation.Pending
            || !OriginalPaymentProofVerifier.IsPrivateKey(claim.AcceptedProofStoredPath)
            || claim.VerifiedAtUtc is not DateTime verifiedAt || verifiedAt > nowUtc
            || verifiedAt < claim.ReceiptAcceptedAtUtc
            || string.IsNullOrWhiteSpace(claim.VerifiedByUserId)
            || string.IsNullOrWhiteSpace(claim.VerificationSource)) return false;
        if (claim.Eligibility is PaymentClaimEligibility.Invalid or PaymentClaimEligibility.Duplicate)
            return PaymentClaimInvestigationPolicy.HasResolvedEvidence(claim, nowUtc);
        if (claim.Eligibility is not (PaymentClaimEligibility.Eligible or PaymentClaimEligibility.Late)
            || claim.VerifiedTransactionAtUtc is not DateTime transaction
            || claim.SubmissionDeadlineUtc is not DateTime deadline
            || claim.SubmissionWindowSeconds <= 0
            || string.IsNullOrWhiteSpace(claim.VerifiedReference)
            || claim.AcceptedProofSha256 is not { Length: 64 } hash
            || !hash.All(char.IsAsciiHexDigit)) return false;
        try
        {
            if (transaction.AddSeconds(claim.SubmissionWindowSeconds) != deadline) return false;
        }
        catch (ArgumentOutOfRangeException) { return false; }
        if (claim.ReceiptAcceptedAtUtc < transaction) return false;
        // A timely receipt may still be ineligible if the actual transaction was
        // outside the original 24-hour window. Never infer that cutoff from the
        // receipt or the competition. Admission can inspect freezing without it,
        // but allocation must supply the authoritative deadlines for every claim.
        if (bookingDeadlinesByPaymentId is null ||
            !bookingDeadlinesByPaymentId.TryGetValue(claim.PaymentId, out var bookingDeadline)) return false;
        var policy = new PaymentPriorityPolicy(new PaymentPriorityOptions
        {
            ReceiptSubmissionWindow = TimeSpan.FromSeconds(claim.SubmissionWindowSeconds)
        });
        var eligible = policy.IsEligibleForBooking(
            new DateTimeOffset(DateTime.SpecifyKind(transaction, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(claim.ReceiptAcceptedAtUtc, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(bookingDeadline, DateTimeKind.Utc)));
        return claim.Eligibility == PaymentClaimEligibility.Eligible ? eligible : !eligible;
    }
}
