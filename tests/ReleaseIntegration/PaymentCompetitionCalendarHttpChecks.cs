using System.Globalization;
using System.Net;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using Microsoft.EntityFrameworkCore;

// Run only in a fresh, retained synthetic ReleaseIntegration SQL database.
internal static class PaymentCompetitionCalendarHttpChecks
{
    public static async Task RunAsync(HttpClient owner, string token, ApplicationDbContext db, int serviceId,
        Action<bool, string> check)
    {
        var day = DateTime.Today.AddDays(900);
        var user = new User { FullName = "Synthetic claim client", Email = Guid.NewGuid().ToString("N") + "@example.test",
            PasswordHash = "Synthetic", Role = "Client" };
        var booking = new Booking { Client = user, ServiceId = serviceId, EventDate = day,
            StartTime = day.AddHours(23), EndTime = day.AddDays(1).AddMinutes(30),
            Status = BookingStatus.AwaitingVerification, FinalPrice = 10000m, BasePrice = 10000m };
        var payment = new Payment { Booking = booking, Amount = 2000m, Status = PaymentStatus.Pending,
            ProofImagePath = "synthetic/private/claim-proof.png" };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        var claim = new PaymentPriorityClaim { PaymentId = payment.Id, ReceiptAcceptedAtUtc = DateTime.UtcNow,
            AcceptedProofSha256 = new string('a', 64) };
        db.PaymentPriorityClaims.Add(claim);
        await db.SaveChangesAsync();

        async Task<HttpStatusCode> PostBlock(DateTime date)
        {
            using var response = await owner.PostAsync("/Calendar/BlockDateAjax", new FormUrlEncodedContent(new Dictionary<string,string> {
                ["BlockDate"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["BlockReason"] = "Synthetic claim protection check", ["__RequestVerificationToken"] = token
            }));
            return response.StatusCode;
        }
        async Task<HttpStatusCode> PostLimit(DateTime date)
        {
            using var response = await owner.PostAsync("/Calendar/SaveDateLimit", new FormUrlEncodedContent(new Dictionary<string,string> {
                ["limitDate"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["recordId"] = "0",
                ["expectedStoredLimit"] = "0", ["newLimit"] = "4", ["__RequestVerificationToken"] = token
            }));
            return response.StatusCode;
        }
        async Task<HttpStatusCode> PostUnblock(int id)
        {
            using var response = await owner.PostAsync("/Calendar/UnblockDateAjax", new FormUrlEncodedContent(new Dictionary<string,string> {
                ["id"] = id.ToString(CultureInfo.InvariantCulture), ["__RequestVerificationToken"] = token
            }));
            return response.StatusCode;
        }
        var results = await Task.WhenAll(PostBlock(day), PostLimit(day), PostBlock(day.AddDays(1)), PostLimit(day.AddDays(1)));
        check(results.All(x => x == HttpStatusCode.Conflict)
            && !await db.BlockedDates.AnyAsync(b => b.Date.Date == day || b.Date.Date == day.AddDays(1))
            && !await db.DateBookingLimits.AnyAsync(b => b.Date.Date == day || b.Date.Date == day.AddDays(1)),
            "Pending payment claim protects both event and buffered next-day calendar settings under concurrent POSTs");

        var existingBlock = new BlockedDate { Date = day.AddDays(1), Reason = "Synthetic existing calendar block" };
        db.BlockedDates.Add(existingBlock);
        await db.SaveChangesAsync();
        check(await PostUnblock(existingBlock.Id) == HttpStatusCode.Conflict
            && await db.BlockedDates.AsNoTracking().AnyAsync(b => b.Id == existingBlock.Id),
            "A buffered active payment claim prevents changing an existing blocked date");

        var unrelated = day.AddDays(3);
        check(await PostLimit(unrelated) == HttpStatusCode.OK
            && await db.DateBookingLimits.AnyAsync(b => b.Date.Date == unrelated && b.MaxBookings == 4),
            "A payment claim does not block an unrelated calendar date");

        claim.Allocation = PaymentClaimAllocation.Resolution;
        claim.AllocationReason = "Synthetic test resolution";
        payment.Status = PaymentStatus.Rejected;
        await db.SaveChangesAsync();
        check(await PostLimit(day) == HttpStatusCode.OK && await PostBlock(day) == HttpStatusCode.OK,
            "Calendar settings become editable after a claim is resolved");
        check(await db.PaymentPriorityClaims.AsNoTracking().AnyAsync(c => c.PaymentId == payment.Id
            && c.Allocation == PaymentClaimAllocation.Resolution),
            "Calendar operations retain resolved payment claim evidence");
    }
}
