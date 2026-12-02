using System.Data;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Draft transactional staging boundary, NOT registered or called by the live upload action.
/// The caller must acquire the complete schedule lock footprint in ascending order, recheck
/// conflict relationships under those locks (including capacity and travel), and save the
/// new Payment in the SAME uncommitted transaction. The caller must also route any standalone
/// resolution claim for Owner review and eventual refund/resolution before committing.
/// This method does not acquire all required locks, commit, award occupancy or issue refunds.
/// </summary>
public static class PaymentCompetitionAdmissionWriter
{
    public sealed record Staged(PaymentPriorityClaim Claim, PaymentCompetitionAdmissionPlanner.Outcome Outcome);

    public static async Task<Staged> StageAsync(ApplicationDbContext db, Payment payment,
        string financialProofRoot, PaymentPriorityOptions options,
        IReadOnlyCollection<Guid> conflictingWindowIds, bool targetUnavailable,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(conflictingWindowIds);
        var tx = db.Database.CurrentTransaction;
        if (!db.Database.IsSqlServer() || tx == null || tx.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Claim admission requires the existing serializable SQL schedule transaction.");
        var policy = new PaymentPriorityPolicy(options);
        if (policy.ReceiptSubmissionWindow.Ticks % TimeSpan.TicksPerSecond != 0
            || policy.ReceiptSubmissionWindow.TotalSeconds > int.MaxValue
            || policy.CompetitionWindow < policy.ReceiptSubmissionWindow)
            throw new InvalidOperationException("Receipt windows must use whole seconds and competition must cover the receipt window.");
        if (payment.Id <= 0 || payment.BookingId <= 0 || payment.Status != PaymentStatus.Pending
            || !string.Equals(payment.PaymentMethod, "GCash", StringComparison.OrdinalIgnoreCase)
            || db.Entry(payment).State != EntityState.Unchanged)
            throw new InvalidOperationException("A newly saved pending GCash payment is required.");
        var booking = await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == payment.BookingId, cancellationToken);
        // Verify at least the target's buffered schedule dates are held. The caller still owns
        // the larger transitive footprint and must recheck it before invoking this writer.
        foreach (var date in BookingSchedulePolicy.LockDates(booking).Distinct().OrderBy(d => d))
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = tx.GetDbTransaction();
            command.CommandText = "SELECT APPLOCK_MODE('public', @resource, 'Transaction');";
            var resource = command.CreateParameter();
            resource.ParameterName = "@resource";
            resource.Value = $"AriesMagicAppointmentSystem:Schedule:{date:yyyyMMdd}";
            command.Parameters.Add(resource);
            if (!string.Equals(Convert.ToString(await command.ExecuteScalarAsync(cancellationToken)), "Exclusive", StringComparison.Ordinal))
                throw new InvalidOperationException("A required schedule lock is missing.");
        }
        if (await db.PaymentPriorityClaims.AnyAsync(c => c.PaymentId == payment.Id, cancellationToken)
            || db.PaymentPriorityClaims.Local.Any(c => c.PaymentId == payment.Id)
            || await db.PaymentProofRevisions.AnyAsync(r => r.PaymentId == payment.Id, cancellationToken))
            throw new InvalidOperationException("Original claim evidence cannot be recreated or transferred to a replacement.");
        var bookingDeadline = await InitialPaymentWindowPolicy.GetDeadlineUtcAsync(db, payment.BookingId);
        if (!bookingDeadline.HasValue)
            throw new InvalidOperationException("The original Staff-approval deadline is unavailable; do not fabricate one.");
        var hash = await OriginalPaymentProofVerifier.CaptureSha256Async(payment.ProofImagePath, financialProofRoot, cancellationToken);
        if (hash is null) throw new InvalidOperationException("The original private receipt could not be anchored.");
        var windows = await db.PaymentCompetitionWindows.AsNoTracking().ToListAsync(cancellationToken);
        var claims = await db.PaymentPriorityClaims.AsNoTracking().ToListAsync(cancellationToken);
        var members = await db.PaymentCompetitionMembers.AsNoTracking().ToListAsync(cancellationToken);
        var accepted = DateTime.UtcNow;
        var decision = PaymentCompetitionAdmissionPlanner.Decide(accepted, conflictingWindowIds, windows, claims, members);
        var deadline = new DateTimeOffset(DateTime.SpecifyKind(bookingDeadline.Value, DateTimeKind.Utc));
        if (targetUnavailable || new DateTimeOffset(accepted) > policy.LatestPossibleReceiptUtc(deadline))
            decision = new(PaymentCompetitionAdmissionPlanner.Outcome.PaymentResolution, Array.Empty<Guid>());
        var claim = new PaymentPriorityClaim
        {
            PaymentId = payment.Id,
            ReceiptAcceptedAtUtc = accepted,
            AcceptedProofStoredPath = payment.ProofImagePath,
            AcceptedProofSha256 = hash,
            SubmissionWindowSeconds = checked((int)policy.ReceiptSubmissionWindow.TotalSeconds),
            // Even a standalone resolution claim remains unresolved until an Owner reviews it.
            AllocationReason = decision.Action == PaymentCompetitionAdmissionPlanner.Outcome.PaymentResolution
                ? "Receipt requires standalone payment resolution; no competition membership was assigned." : null
        };
        db.PaymentPriorityClaims.Add(claim);
        if (decision.Action == PaymentCompetitionAdmissionPlanner.Outcome.OpenWindow)
        {
            var window = new PaymentCompetitionWindow
            {
                Id = Guid.NewGuid(), SeedPaymentId = payment.Id, OpenedAtUtc = accepted,
                ClosesAtUtc = policy.CompetitionCloseUtc(new DateTimeOffset(accepted)).UtcDateTime
            };
            db.PaymentCompetitionWindows.Add(window);
            db.PaymentCompetitionMembers.Add(new PaymentCompetitionMember
            { WindowId = window.Id, PaymentId = payment.Id, JoinedAtUtc = accepted });
        }
        else if (decision.Action == PaymentCompetitionAdmissionPlanner.Outcome.JoinWindows)
        {
            foreach (var windowId in decision.WindowIds)
                db.PaymentCompetitionMembers.Add(new PaymentCompetitionMember
                { WindowId = windowId, PaymentId = payment.Id, JoinedAtUtc = accepted });
        }
        // Intentionally leave commit and all downstream financial/booking mutations to the caller.
        await db.SaveChangesAsync(cancellationToken);
        return new Staged(claim, decision.Action);
    }
}
