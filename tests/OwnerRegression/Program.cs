using System.Reflection;
using System.Text;
using AriesMagicAppointmentSystem.Controllers;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using AriesMagicAppointmentSystem.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Data.SqlClient;

var checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAILED: " + name);
    checks++;
    Console.WriteLine("PASS: " + name);
}
ClientHubRegression.Run(Check);
await DatabaseStartupRegression.RunAsync(Check);
await ProductionHardeningRegression.RunAsync(Check);
await DeploymentReadinessRegression.RunAsync(Check);
await StaticFileSecurityRegression.RunAsync(Check);
foreach(var value in new[] { "unsuccessful", "unpaid", "not completed", "pending", "failed", "" })
    Check(!OcrComparison.IsSuccessful(value), "Reject positive OCR match for " + value);
Check(OcrComparison.IsSuccessful("Completed"), "Completed status matches");
Check(OcrComparison.ReceiverMatches("Aries Magic", "Aries Magic"), "Registered receiver matches");
Check(!OcrComparison.ReceiverMatches("Aries", "Aries Magic"), "Partial receiver does not match");
foreach(var name in new[] { "VerifyConfirmed", "RejectConfirmed", "RequestAdditionalEvidence", "ApproveRefund", "RejectRefund", "UploadRefundProof", "MarkAsRefunded" })
{
    var method = typeof(PaymentsController).GetMethod(name)!;
    Check(method.GetCustomAttributes<AuthorizeAttribute>().Any(a => a.Roles == "Owner"), name + " is Owner-only");
    Check(method.GetCustomAttributes<ValidateAntiForgeryTokenAttribute>().Any(), name + " requires anti-forgery");
}
var retainedSql = args.SequenceEqual(new[] { "--isolated-owner-sql" });
if (!retainedSql && args.Contains("--isolated-owner-sql"))
    throw new ArgumentException("--isolated-owner-sql cannot be combined with other options.");
var database = (retainedSql ? "AriesMagic_IntegrationTest_" : "AriesOwnerRegression_") + Guid.NewGuid().ToString("N");
var localInstance = Environment.GetEnvironmentVariable("ARIES_TEST_LOCALDB_INSTANCE") ?? "MSSQLLocalDB";
if (!System.Text.RegularExpressions.Regex.IsMatch(localInstance, "^[A-Za-z][A-Za-z0-9_-]{0,63}$")) throw new Exception("Invalid local test instance name.");
// Explicit opt-in to the existing local default SQL instance; database name stays disposable and generated.
var testServer = retainedSql ? @".\MSSQLSERVER01" : args.Contains("--local-sql") ? "." : @"(localdb)\" + localInstance;
var options = new DbContextOptionsBuilder<ApplicationDbContext>()
    .UseSqlServer("Server=" + testServer + ";Database=" + database + ";Trusted_Connection=True;TrustServerCertificate=True").Options;
await using var db = new ApplicationDbContext(options);
var createdIsolatedDatabase = false;
try
{
    if (retainedSql)
    {
        // A generated identifier is the only database this mode may create or modify.
        if (!System.Text.RegularExpressions.Regex.IsMatch(database, @"\AAriesMagic_IntegrationTest_[0-9a-f]{32}\z"))
            throw new InvalidOperationException("Invalid isolated database name.");
        var master = new SqlConnectionStringBuilder
        {
            DataSource = testServer,
            InitialCatalog = "master",
            IntegratedSecurity = true,
            TrustServerCertificate = true
        };
        await using var connection = new SqlConnection(master.ConnectionString);
        await connection.OpenAsync();
        await using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT DB_ID(@name)";
            exists.Parameters.AddWithValue("@name", database);
            var existingId = await exists.ExecuteScalarAsync();
            if (existingId is not null and not DBNull)
                throw new InvalidOperationException("The generated isolated database already exists.");
        }
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = $"CREATE DATABASE [{database}]";
            await create.ExecuteNonQueryAsync();
        }
        createdIsolatedDatabase = true;
        Console.WriteLine($"ISOLATED SQL TARGET: server={testServer}; new database={database}; it will be retained.");
    }
    await db.Database.EnsureCreatedAsync();
    await DeploymentReadinessRegression.ValidateInventoryAsync(db, Check);
    var client = new User { FullName = "Regression Client", Email = "regression@example.test", Role = "Client" };
    var service = new Service { Name = "Regression Package", Price = 10000, DurationInHours = 2 };
    var active = new Booking { Client = client, Service = service, PackageName = service.Name, EventDate = new(2025,1,20), StartTime = new(2025,1,20,10,0,0), EndTime = new(2025,1,20,12,0,0), FinalPrice = 10000, Status = BookingStatus.Confirmed };
    var cancelled = new Booking { Client = client, Service = service, PackageName = service.Name, EventDate = new(2025,1,21), StartTime = new(2025,1,21,10,0,0), EndTime = new(2025,1,21,12,0,0), FinalPrice = 10000, Status = BookingStatus.Cancelled };
    var excluded = new Booking { Client = client, Service = service, PackageName = service.Name, EventDate = new(2025,2,20), StartTime = new(2025,2,20,10,0,0), EndTime = new(2025,2,20,12,0,0), FinalPrice = 10000, Status = BookingStatus.Confirmed };
    db.Bookings.AddRange(active, cancelled, excluded);
    await db.SaveChangesAsync();
    var receipt = new Payment { Booking = active, Amount = 3000, Status = PaymentStatus.Verified, VerifiedAt = new(2024,12,15), UploadedAt = new(2024,12,14) };
    var cancelledReceipt = new Payment { Booking = cancelled, Amount = 2000, Status = PaymentStatus.Verified, VerifiedAt = new(2025,1,15) };
    var excludedReceipt = new Payment { Booking = excluded, Amount = 9000, Status = PaymentStatus.Verified, VerifiedAt = new(2025,1,15) };
    var pending = new Payment { Booking = active, Amount = 500, Status = PaymentStatus.Pending };
    db.Payments.AddRange(receipt, cancelledReceipt, excludedReceipt, pending);
    await db.SaveChangesAsync();
    db.RefundRequests.AddRange(
        new RefundRequest { Booking = cancelled, OriginalPayment = cancelledReceipt, Amount = 2000, ApprovedAmount = 1000, Status = RefundStatus.Refunded },
        new RefundRequest { Booking = active, OriginalPayment = receipt, Amount = 700, Status = RefundStatus.Approved });
    await db.SaveChangesAsync();
    var financials = new PaymentFinancialService(db);
    var finance = await financials.GetSummaryAsync(active.Id);
    Check(finance.TotalVerifiedPayments == 3000 && finance.RemainingBalance == 7000, "Pending payment never reduces balance");
    Check(finance.CompletedRefunds == 0 && finance.NetCollected == 3000, "Approved refund never reduces collected revenue");
    var reports = new ReportsController(db, financials);
    var view = (ViewResult)await reports.Index(new(2025,1,1), new(2025,1,31), 1, 2025, service.Name, null);
    var report = (ReportDashboardViewModel)view.Model!;
    Check(report.TotalBookings == 2, "Report filters use event dates");
    Check(report.TotalCollectedRevenue == 5000, "Collections include selected cancelled booking and earlier receipt");
    Check(report.RefundsIssued == 1000 && report.NetCollectedRevenue == 4000, "Only completed refunds reduce net revenue");
    Check(report.OutstandingReceivables == 7000, "Cancelled booking is not an outstanding receivable");
    Check(report.MonthlyRevenue.Sum() == report.TotalCollectedRevenue, "Trend collections reconcile to financial summary");
    Check(report.PackageRevenue.Sum() == report.NetCollectedRevenue, "Package revenue reconciles to total");
    Check(report.MonthlyLabels.Contains("Dec 2024"), "Historical collection month remains visible");
    var export = (FileContentResult)await reports.ExportCsv(new(2025,1,1), new(2025,1,31), 1, 2025, service.Name, null);
    var csv = Encoding.UTF8.GetString(export.FileContents);
    Check(csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 3, "CSV uses same booking cohort");
    Check(await reports.ExportCsv(new(2025,2,1), new(2025,1,1), null, null, null, null) is BadRequestObjectResult, "Invalid export range rejected");
    var payments = new PaymentsController(db, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), financials, ScheduleTestDependencies.Lock(db), ScheduleTestDependencies.Distance());
    var http = new DefaultHttpContext();
    payments.ControllerContext = new ControllerContext { HttpContext = http };
    payments.TempData = new TempDataDictionary(http, new EmptyTempData());
    Check(await payments.RejectConfirmed(pending.Id, " ") is RedirectToActionResult && pending.Status == PaymentStatus.Pending, "Payment rejection requires reason before mutation");
    Check(await payments.RejectRefund(1, "") is RedirectToActionResult, "Refund rejection requires reason");
    var oldOcr = new OcrVerification { Payment = pending, VerificationPurpose = OcrVerificationPurposes.PaymentProof, VerificationResult = OcrVerificationResults.MismatchDetected, ProcessedAt = new(2025,1,1) };
    var newOcr = new OcrVerification { Payment = pending, VerificationPurpose = OcrVerificationPurposes.PaymentProof, VerificationResult = OcrVerificationResults.LikelyMatch, ProcessedAt = new(2025,1,2) };
    db.OcrVerifications.AddRange(oldOcr, newOcr);
    await db.SaveChangesAsync();
    var queue = (ViewResult)await payments.PendingVerification("mismatch");
    Check(!((IEnumerable<Payment>)queue.Model!).Any(), "Old OCR mismatch is excluded after replacement");
    await InterfaceRegression.RunAsync(db, Check);
    await ThreeRoleSecurityRegression.RunAsync(db, Check);
    await OwnerTransferRegression.RunAsync(db,Check);
    await OwnerBusinessActivityRegression.RunAsync(db,Check);
    await OwnerArchivesRegression.RunAsync(db,Check);
    // Dashboard fixtures deliberately occupy overnight slots. Check same-day availability
    // before inserting them, including when the runner and Manila are on different dates.
    if (!args.Contains("--owner-round1")) await ClientRegression.RunAsync(db, Check);
    var dashboards = await DashboardRegression.RunAsync(db, Check);
    await ProfileRegression.RunAsync(db, Check);
    await HistoryRegression.RunAsync(db, Check);
    await CatalogInclusionRegression.RunAsync(db, Check);
    await SecurityRegression.RunAsync(db, Check);
    await SecurityHttpRegression.RunAsync(db, Check);
    if (args.Contains("--render"))
    {
        await SnapshotRenderer.RenderAsync(options, report, active, pending, service,
            await db.RefundRequests.Include(r=>r.Booking).ThenInclude(b=>b!.Client).Include(r=>r.OriginalPayment).FirstAsync(),
            finance, dashboards);
        Check(true, "Owner pages render with isolated fixture data");
    }
    await PaymentProofStorageRegression.RunAsync(db, Check);
    await OwnerRound2Regression.RunAsync(db, Check);
    await CalendarDateLimitRegression.RunAsync(db, Check);
    Console.WriteLine("SUCCESS: " + checks + " Owner regression checks passed.");
}
finally
{
    if (retainedSql)
    {
        if (createdIsolatedDatabase)
            Console.WriteLine($"RETAINED TEST DATABASE: {database} on {testServer}.");
    }
    else
        await db.Database.EnsureDeletedAsync();
}
sealed class EmptyTempData : ITempDataProvider
{
    public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
    public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
}
