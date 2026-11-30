using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using Microsoft.EntityFrameworkCore;

internal static class RefundOccupancyTests
{
    public static void Run()
    {
        var checks = 0;
        void Check(bool result, string message)
        {
            if (!result) throw new Exception("REFUND OCCUPANCY FAILED: " + message);
            Console.WriteLine("PASS: " + message);
            checks++;
        }

        var late = new Booking { Id = 1, Status = BookingStatus.Cancelled,
            CancellationSource = BookingSchedulePolicy.EarlierPaymentSecuredSlotSource,
            RefundEligible = true, RefundEligibilityReason = "PaymentReceivedSlotUnavailable" };
        var proof = new Payment { Id = 11, Booking = late, Status = PaymentStatus.Pending };
        bool Occupied(Booking booking, params Payment[] payments) => BookingSchedulePolicy.ScheduleOccupancy(
            new[] { booking }.AsQueryable(), payments.AsQueryable()).Any();

        Check(!Occupied(late, proof), "Late receipt pending review does not reserve an already secured slot");
        proof.Status = PaymentStatus.AdditionalEvidenceRequired;
        Check(!Occupied(late, proof), "Late receipt awaiting replacement evidence does not occupy");
        proof.Status = PaymentStatus.Verified;
        Check(!Occupied(late, proof), "Verified late receipt remains refund evidence, not a reservation");
        proof.Status = PaymentStatus.Rejected;
        Check(!Occupied(late, proof), "Rejected late receipt does not occupy");

        // Refund requests do not update payment status or the booking's cancellation source.
        // This deliberately tests policy input only; HTTP and SQL transitions need integration tests.
        proof.Status = PaymentStatus.Verified;
        var refund = new RefundRequest { Booking = late, OriginalPayment = proof };
        foreach (var status in new[] { RefundStatus.Pending, RefundStatus.UnderReview,
                     RefundStatus.Approved, RefundStatus.RefundProcessing, RefundStatus.Refunded, RefundStatus.Rejected })
        {
            refund.Status = status;
            Check(!Occupied(late, proof), $"Late-receipt refund status {status} does not recreate schedule occupancy");
        }

        var regular = new Booking { Id = 2, Status = BookingStatus.AwaitingVerification };
        var regularProof = new Payment { Booking = regular, Status = PaymentStatus.Pending };
        Check(Occupied(regular, regularProof), "Normal pending proof continues to reserve the slot");
        regularProof.Status = PaymentStatus.Verified;
        Check(Occupied(regular, regularProof), "Normal verified payment continues to reserve the slot");
        foreach (var source in new[] { "Client24HourWindow", "StaffApprovedClientRequest" })
        {
            regular.Status = BookingStatus.Cancelled;
            regular.CancellationSource = source;
            Check(Occupied(regular, regularProof), $"Verified-payment cancellation {source} remains occupied");
        }
        regular.CancellationSource = null;
        Check(Occupied(regular, regularProof), "Legacy cancellation with a verified payment remains occupied");
        regular.CancellationSource = BookingCancellationPolicy.OwnerCancellationSource;
        Check(!Occupied(regular, regularProof), "Owner cancellation continues to release the slot");
        regularProof.Status = PaymentStatus.Pending;
        Check(!Occupied(regular, regularProof), "Owner-cancelled pending proof does not recreate occupancy");
        regular.Status = BookingStatus.Pending;
        Check(!Occupied(regular), "Unreserved pending request remains unoccupied");
        regular.Status = BookingStatus.Confirmed;
        regular.CancellationSource = BookingSchedulePolicy.EarlierPaymentSecuredSlotSource;
        Check(Occupied(regular), "Confirmed booking remains occupied even with an inconsistent cancellation marker");

        using var context = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseSqlServer("Server=(local);Database=TranslationOnly;Integrated Security=true;TrustServerCertificate=true")
            .Options);
        var query = BookingSchedulePolicy.ScheduleOccupancy(context.Bookings.AsNoTracking(), context.Payments.AsNoTracking()).ToQueryString();
        Check(query.Contains("CancellationSource", StringComparison.OrdinalIgnoreCase)
            && query.Contains(BookingSchedulePolicy.EarlierPaymentSecuredSlotSource, StringComparison.Ordinal),
            "SQL Server provider translates the narrow late-receipt exclusion without connecting");
        Console.WriteLine($"SUCCESS: {checks} in-memory/translation refund occupancy checks passed; no SQL connection used.");
    }
}
