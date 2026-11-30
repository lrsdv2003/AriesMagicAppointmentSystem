using System.Data;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Protects a provisional claim's own booking from being changed while payment
/// priority is unresolved. The caller must first acquire every buffered schedule
/// date lock for that booking, re-read its current schedule under those locks,
/// and keep the serializable transaction open through the write. This guard does
/// not decide whether another booking conflicts with the claim and is not an
/// admission or allocation service.
/// </summary>
public static class PaymentCompetitionMutationGuard
{
    public static async Task<bool> HasUnallocatedClaimAsync(
        ApplicationDbContext db, int bookingId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (bookingId <= 0) throw new ArgumentOutOfRangeException(nameof(bookingId));
        var tx = db.Database.CurrentTransaction;
        if (tx == null || tx.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Payment competition mutation checks require a serializable transaction and schedule locks.");

        return await HasUnallocatedClaimForDisplayAsync(db, bookingId, cancellationToken);
    }

    /// <summary>
    /// Read-only snapshot for rendering eligibility. It does not authorize a write.
    /// Mutating callers must use HasUnallocatedClaimAsync under schedule locks.
    /// </summary>
    public static async Task<bool> HasUnallocatedClaimForDisplayAsync(
        ApplicationDbContext db, int bookingId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (bookingId <= 0) throw new ArgumentOutOfRangeException(nameof(bookingId));
        // Unknown states are also held, so an invalid state cannot silently release
        // evidence from an unresolved competition. Existing bookings have no claim.
        return await db.PaymentPriorityClaims.AsNoTracking().AnyAsync(c => c.Payment.BookingId == bookingId
            && c.Allocation != PaymentClaimAllocation.Winner
            && c.Allocation != PaymentClaimAllocation.Lost
            && c.Allocation != PaymentClaimAllocation.Resolution, cancellationToken);
    }
}
