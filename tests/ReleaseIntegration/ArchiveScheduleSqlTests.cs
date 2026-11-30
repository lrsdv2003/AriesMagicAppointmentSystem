using System.Text.RegularExpressions;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using AriesMagicAppointmentSystem.ViewModels;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

// SQL-only fixture. Run only against a separately created, disposable-by-name test DB;
// it intentionally retains all data for inspection and does not drop the database.
internal static class ArchiveScheduleSqlTests
{
    private sealed class DeniedLock : IScheduleApplicationLock
    {
        public int Calls { get; private set; }
        public Task<ScheduleApplicationLockResult> AcquireAsync(DateTime date, CancellationToken cancellationToken = default)
        { Calls++; return Task.FromResult(new ScheduleApplicationLockResult(false, "Synthetic lock denial")); }
    }

    private sealed class FailingFinance(IPaymentFinancialService inner, int failingId) : IPaymentFinancialService
    {
        public Task<BookingFinancialSummaryViewModel> GetSummaryAsync(int bookingId) => bookingId == failingId
            ? Task.FromException<BookingFinancialSummaryViewModel>(new InvalidOperationException("Synthetic archival failure"))
            : inner.GetSummaryAsync(bookingId);
        public Task<Dictionary<int, BookingFinancialSummaryViewModel>> GetSummariesAsync(IEnumerable<int> ids) => inner.GetSummariesAsync(ids);
        public BookingFinancialSummaryViewModel Calculate(Booking booking, IEnumerable<Payment> payments, IEnumerable<RefundRequest> refunds)
            => inner.Calculate(booking, payments, refunds);
    }

    public static async Task RunAsync(ApplicationDbContext db, UserManager<ApplicationUser> users, Action<bool, string> check)
    {
        if (!db.Database.IsSqlServer()) throw new InvalidOperationException("These tests require SQL Server.");
        var database = new SqlConnectionStringBuilder(db.Database.GetConnectionString()).InitialCatalog;
        if (!Regex.IsMatch(database, "^AriesMagic_IntegrationTest_[A-Za-z0-9_]+$"))
            throw new InvalidOperationException("Archival tests require a specifically named isolated test database.");
        var client = new User { FullName="Synthetic archive fixture", Email=$"archive-{Guid.NewGuid():N}@example.test", PasswordHash="fixture", Role="Client" };
        var service = new Service { Name="Synthetic archive service", Price=2000m, DurationInHours=1 };
        var date = FeedbackPolicy.BusinessNow.Date.AddYears(-50);
        while (await db.Bookings.AnyAsync(b => b.EventDate.Date == date)) date=date.AddDays(1);
        Booking Make(int hour, double? lat) => new() { Client=client, Service=service, EventType="Synthetic", Motif="Synthetic",
            PartyVenue="Synthetic fixture", ContactPerson="Synthetic", EventDate=date, StartTime=date.AddHours(hour),
            EndTime=date.AddHours(hour+1), Status=BookingStatus.Confirmed, FinalPrice=2000m,
            VenueLatitude=lat, VenueLongitude=lat.HasValue ? 121.1258 : null };
        var previous=Make(8,null); var middle=Make(11,14.58125); var next=Make(14,14.58125);
        db.Bookings.AddRange(previous,middle,next);
        db.Payments.AddRange(new Payment { Booking=previous, Amount=2000m, Status=PaymentStatus.Verified },
            new Payment { Booking=next, Amount=2000m, Status=PaymentStatus.Verified });
        await db.SaveChangesAsync();
        var distance=new VenueDistanceService(Options.Create(new VenueDistanceOptions { BaseLatitude=14.58125, BaseLongitude=121.1258 }));
        var finance=new PaymentFinancialService(db);
        var denied=new DeniedLock();
        await new HistoryService(db,users,finance,denied,distance).ArchiveDueBookingsAsync();
        check(denied.Calls>0 && await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==middle.Id && b.Status==BookingStatus.Confirmed)
            && !await db.BookingTimelines.AsNoTracking().AnyAsync(t=>t.BookingId==middle.Id && t.EventType==TimelineEventType.BookingCompleted),
            "Archival lock denial leaves the booking and completion timeline untouched");

        var actualLock=new SqlServerScheduleApplicationLock(db);
        await new HistoryService(db,users,finance,actualLock,distance).ArchiveDueBookingsAsync();
        check(await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==middle.Id && b.Status==BookingStatus.Confirmed)
            && !await db.BookingTimelines.AsNoTracking().AnyAsync(t=>t.BookingId==middle.Id && t.EventType==TimelineEventType.BookingCompleted),
            "Archival fails closed when its newly adjacent predecessor venue is unknown");
        await db.Entry(previous).ReloadAsync(); previous.VenueLatitude=14.58125; previous.VenueLongitude=121.1258; await db.SaveChangesAsync();
        await new HistoryService(db,users,finance,actualLock,distance).ArchiveDueBookingsAsync();
        check(await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==middle.Id && b.Status==BookingStatus.Completed)
            && await db.BookingTimelines.AsNoTracking().CountAsync(t=>t.BookingId==middle.Id && t.EventType==TimelineEventType.BookingCompleted)==1,
            "Archival commits once the newly adjacent route is feasible");
        check(await BookingSchedulePolicy.ScheduleOccupancy(db.Bookings.AsNoTracking(),db.Payments.AsNoTracking())
            .CountAsync(b=>b.Id==previous.Id || b.Id==next.Id)==2,
            "Completed bookings with verified payments preserve existing occupancy semantics");

        var rollbackDay=date.AddDays(-1);
        var rollback = new Booking { Client=client, Service=service, EventType="Synthetic", Motif="Synthetic", PartyVenue="Synthetic",
            ContactPerson="Synthetic", EventDate=rollbackDay, StartTime=rollbackDay.AddHours(8), EndTime=rollbackDay.AddHours(9),
            Status=BookingStatus.Confirmed, FinalPrice=2000m, VenueLatitude=14.58125, VenueLongitude=121.1258 };
        db.Bookings.Add(rollback); await db.SaveChangesAsync();
        var threw=false;
        try { await new HistoryService(db,users,new FailingFinance(finance,rollback.Id),actualLock,distance).ArchiveDueBookingsAsync(); }
        catch (InvalidOperationException ex) when (ex.Message=="Synthetic archival failure") { threw=true; }
        check(threw && await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==rollback.Id && b.Status==BookingStatus.Confirmed)
            && !await db.BookingTimelines.AsNoTracking().AnyAsync(t=>t.BookingId==rollback.Id && t.EventType==TimelineEventType.BookingCompleted),
            "Archival exception rolls back the booking and completion timeline");
        await db.SaveChangesAsync();
        check(await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==rollback.Id && b.Status==BookingStatus.Confirmed),
            "A later save cannot persist tracked state from the failed archival");
    }
}
