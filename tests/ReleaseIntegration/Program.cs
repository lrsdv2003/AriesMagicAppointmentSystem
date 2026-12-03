using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using AriesMagicAppointmentSystem.ViewComponents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

internal static class ReleaseIntegrationRunner
{
    static int checks;
    static double restoreSeconds;
    static void Check(bool value, string name) { if (!value) throw new Exception("FAILED: " + name); checks++; Console.WriteLine("PASS: " + name); }
    static string Password() => Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
    static string Token(string html) => WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value);
    static async Task<string> GetToken(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var html = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != HttpStatusCode.OK || Token(html).Length == 0) throw new Exception("Token page failed: " + path + " HTTP " + (int)response.StatusCode);
        return Token(html);
    }
    static Task<HttpResponseMessage> Post(HttpClient client, string path, string token, params (string,string)[] values)
        => client.PostAsync(path, new FormUrlEncodedContent(values.Select(x => new KeyValuePair<string,string>(x.Item1,x.Item2)).Append(new("__RequestVerificationToken", token))));
    static async Task<HttpClient> Login(ReleaseFactory factory, string role, string password)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var token = await GetToken(client, "/Account/Login");
        using var response = await Post(client, "/Account/Login", token, ("Email", role.ToLowerInvariant()+"@example.test"), ("Password",password));
        Check(response.StatusCode == HttpStatusCode.Redirect && response.Headers.TryGetValues("Set-Cookie", out var cookies) && cookies.Any(x => x.Contains(".AspNetCore.Identity.Application=")), role + " real Identity login issues cookie");
        var landing = role switch
        {
            "Owner" => "/Dashboard/Owner",
            "Staff" => "/Dashboard/Staff",
            _ => "/Bookings/MyBookings"
        };
        Check(response.Headers.Location?.OriginalString == landing, role + " login opens " + landing);
        return client;
    }
    static async Task Main(string[] args)
    {
        Check(PaymentOptions.Build(10000m, 0m).Select(o => (o.Key, o.Amount)).SequenceEqual(new[] { ("Minimum", 2000m), ("Half", 5000m), ("Full", 10000m) }), "Initial payment options are server-calculated from the final total");
        Check(PaymentOptions.Build(3000m, 0m).Select(o => (o.Key, o.Amount)).SequenceEqual(new[] { ("Minimum", 2000m), ("Full", 3000m) }), "Invalid 50 percent option is omitted without lowering the minimum");
        Check(PaymentOptions.Build(2000m, 0m).Select(o => (o.Key, o.Amount)).SequenceEqual(new[] { ("Minimum", 2000m) }), "Duplicate full/minimum amount is shown once");
        Check(PaymentOptions.Build(1999.99m, 0m).Count == 0, "Below-minimum totals produce no invalid payment option");
        Check(PaymentOptions.Build(10000m, 2000m).Count == 0, "Verified initial payment locks additional client upload choices");
        var cancellationTime = new DateTime(2026, 11, 3, 12, 0, 0, DateTimeKind.Utc);
        var cancellationPayment = new Payment { Status = PaymentStatus.Verified, InitialVerificationAtUtc = cancellationTime };
        var cancellationBooking = new Booking
        {
            Status = BookingStatus.Confirmed,
            StartTime = new DateTime(2026, 11, 5, 12, 0, 0),
            EndTime = new DateTime(2026, 11, 5, 13, 0, 0)
        };
        Check(BookingCancellationPolicy.IsClientDirectCancellationAllowed(cancellationBooking, cancellationPayment, cancellationTime.AddHours(23).AddMinutes(59)), "Client may cancel strictly before the verified 24-hour deadline");
        Check(!BookingCancellationPolicy.IsClientDirectCancellationAllowed(cancellationBooking, cancellationPayment, cancellationTime.AddHours(24)), "Client cancellation is denied at the exact 24-hour deadline");
        Check(!BookingCancellationPolicy.IsClientDirectCancellationAllowed(cancellationBooking, cancellationPayment, cancellationTime.AddMinutes(-1)), "Client cancellation is denied before verification");
        Check(!BookingCancellationPolicy.IsClientDirectCancellationAllowed(cancellationBooking, new Payment { Status = PaymentStatus.Pending, InitialVerificationAtUtc = cancellationTime }, cancellationTime.AddHours(1)), "Pending payment does not start the Client cancellation window");
        Check(!BookingCancellationPolicy.IsClientDirectCancellationAllowed(cancellationBooking, new Payment { Status = PaymentStatus.Verified }, cancellationTime.AddHours(1)), "Legacy verified records without an immutable UTC timestamp are not assigned a fabricated window");
        Check(!BookingCancellationPolicy.IsClientDirectCancellationAllowed(new Booking { Status = BookingStatus.Completed }, cancellationPayment, cancellationTime.AddHours(1)), "Completed booking cannot be directly cancelled");
        Check(!BookingCancellationPolicy.IsClientDirectCancellationAllowed(new Booking { Status = BookingStatus.Confirmed, RefundEligible = true }, cancellationPayment, cancellationTime.AddHours(1)), "Already refund-eligible booking cannot be cancelled again");
        var policyBooking = new Booking { EventDate = new DateTime(2030, 1, 1), StartTime = new DateTime(2030, 1, 1, 22, 30, 0), EndTime = new DateTime(2030, 1, 2, 1, 0, 0) };
        Check(ReschedulePolicy.TrySchedule(policyBooking, new DateTime(2030, 1, 3), TimeSpan.FromHours(23), out var policyStart, out var policyEnd)
            && policyEnd == new DateTime(2030, 1, 4, 1, 30, 0), "Reschedule policy preserves historical overnight duration");
        Check(!ReschedulePolicy.TrySchedule(policyBooking, policyBooking.EventDate, policyBooking.StartTime.TimeOfDay, out _, out _), "Reschedule policy rejects unchanged schedule");
        Check(!ReschedulePolicy.TrySchedule(policyBooking, new DateTime(2030, 1, 3), TimeSpan.FromDays(1), out _, out _), "Reschedule policy rejects invalid time of day");
        Check(!ReschedulePolicy.OriginalMatches(new RescheduleRequest(), policyBooking), "Reschedule policy refuses missing historical snapshot");
        if(args.SequenceEqual(new[]{"--reschedule-policy-only"})) return;
        if(args.SequenceEqual(new[]{"--payment-priority-policy-only"})) { PaymentPriorityPolicyTests.Run(); PaymentCompetitionPlannerTests.Run(); PaymentCompetitionConflictAnalyzerTests.Run(); PaymentCompetitionAllocationPlannerTests.Run(); await OriginalPaymentProofVerifierTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--confirmed-booking-change-policy-only"})) { ConfirmedBookingChangePolicyTests.Run(); return; }
        if(args.SequenceEqual(new[]{"--payment-window-only"})) { await InitialPaymentWindowTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--pro-max-event-fields"})) { ProMaxEventDetailsTests.Run(); return; }
        if(args.SequenceEqual(new[]{"--pro-max-refund-seed"})) { await ProMaxRefundFixtureSeed.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--age-release-payment-window"})) { await PaymentWindowFixtureAdjust.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--unified-messaging-only"})) { await UnifiedMessagingTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--unified-messaging-redesign-only"})) { await UnifiedMessagingRedesignTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--unified-profile-only"})) { await UnifiedProfileIntegrationTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--staff-priority-only"})) { await StaffPriorityWorkspaceTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--staff-bookings-table-only"})) { await StaffBookingsTableTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--staff-unified-booking-details-only"})) { await StaffUnifiedBookingDetailsTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--staff-calendar-table-only"})) { await StaffCalendarTableTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--staff-reschedules-table-only"})) { await StaffRescheduleTableTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--staff-history-table-only"})) { await StaffHistoryTableTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--internal-workspaces-ui-fixture"})) { await InternalWorkspaceFixture.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--internal-workspaces-empty-fixture"})) { await InternalWorkspaceFixture.RunAsync(empty:true); return; }
        if(args.SequenceEqual(new[]{"--auth-ui-fixture"})) { await AuthBrowserFixture.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--booking-ui-fixture"})) { await BookingBrowserFixture.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--client-hub-ui-fixture"})) { await BookingBrowserFixture.RunAsync(hubPreview:true); return; }
        if(args.SequenceEqual(new[]{"--midnight-ui-fixture"})) { await BookingBrowserFixture.RunAsync(midnightPreview:true); return; }
        if(args.SequenceEqual(new[]{"--release-review-ui-fixture"})) { await BookingBrowserFixture.RunAsync(releaseReview:true); return; }
        if(args.SequenceEqual(new[]{"--manual-ui-preview"})) { await BookingBrowserFixture.RunAsync(manualPreview:true); return; }
        if(args.SequenceEqual(new[]{"--browser-acceptance-host"})) { await BrowserAcceptanceHost.ExecuteAsync(); return; }
        if(args.SequenceEqual(new[]{"--business-browser-host"})) { await BusinessAcceptanceHost.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--isolated-business-browser-host"})) { await BusinessAcceptanceHost.RunAsync(retainedSql:true); return; }
        if(args.SequenceEqual(new[]{"--final-ui-browser-host"})) { await BusinessAcceptanceHost.RunAsync(finalUi:true); return; }
        if(args.SequenceEqual(new[]{"--independent-findings"})) { await IndependentFindingsReview.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--isolated-http-sql"})) { await IndependentFindingsReview.RunAsync(retainedSql:true); return; }
        if(args.SequenceEqual(new[]{"--reproduce-findings"})) { await IndependentFindingsReview.RunAsync(reproduce:true); return; }
        if(args.SequenceEqual(new[]{"--isolated-schedule-sql"})) { await IsolatedScheduleSqlChecks.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--location-only"})) { SchedulingIntegrityTests.Run(); RefundOccupancyTests.Run(); await LocationUpgradeTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--ocr-amount-only"})) { OcrAmountRegressionTests.Run(); return; }
        if(args.SequenceEqual(new[]{"--personnel-only"})) { await PersonnelProvisioningTests.RunAsync(); return; }
        if(args.SequenceEqual(new[]{"--personnel-operator-only"})) { await PersonnelOperatorContractTests.RunAsync(); return; }
        var isolatedVenueOnly = args.SequenceEqual(new[]{"--isolated-venue-only"});
        var retainedFullSql = isolatedVenueOnly || args.SequenceEqual(new[]{"--isolated-full-sql"});
        if(args.Length != 0 && !retainedFullSql) throw new ArgumentException("Unknown test mode.");
        Environment.SetEnvironmentVariable("BackgroundJobs__Enabled", "false");
        Environment.SetEnvironmentVariable("Database__InitializeOnStartup", "false");
        var database = (retainedFullSql ? "AriesMagic_IntegrationTest_" : "AriesReleaseIntegration_") + Guid.NewGuid().ToString("N");
        var localInstance = Environment.GetEnvironmentVariable("ARIES_TEST_LOCALDB_INSTANCE") ?? "MSSQLLocalDB";
        if (!Regex.IsMatch(localInstance, "^[A-Za-z][A-Za-z0-9_-]{0,63}$")) throw new Exception("Invalid local test instance name.");
        var connection = retainedFullSql ? $"Server=.\\MSSQLSERVER01;Database={database};Integrated Security=True;TrustServerCertificate=True" : Environment.GetEnvironmentVariable("ARIES_TEST_USE_DEFAULT_SQL")=="true"?$"Server=.;Database={database};Integrated Security=True;TrustServerCertificate=True":$"Server=(localdb)\\{localInstance};Database={database};Integrated Security=True;TrustServerCertificate=True";
        if (retainedFullSql)
        {
            if (!Regex.IsMatch(database, "^AriesMagic_IntegrationTest_[0-9a-f]{32}$")) throw new Exception("Unsafe isolated SQL target.");
            await using var master = new SqlConnection(new SqlConnectionStringBuilder(connection) { InitialCatalog = "master" }.ConnectionString);
            await master.OpenAsync();
            using (var check = new SqlCommand("SELECT DB_ID(@name)", master)) {
                check.Parameters.AddWithValue("@name", database);
                if (await check.ExecuteScalarAsync() is not DBNull) throw new Exception("Isolated database already exists.");
            }
            using (var create = new SqlCommand($"CREATE DATABASE [{database}]", master)) await create.ExecuteNonQueryAsync();
            Console.WriteLine($"ISOLATED SQL TARGET: server=.\\MSSQLSERVER01; new database={database}; it will be retained.");
        }
        var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(connection).Options;
        // Native Windows OCR cannot reliably open deeply nested checkout paths.
        var root = Path.Combine(Path.GetTempPath(), database);
        Directory.CreateDirectory(root);
        await using var db = new ApplicationDbContext(options);
        await using var smtp = new SmtpFixture(); smtp.Start();
        var mapBuilder = WebApplication.CreateBuilder(); mapBuilder.Logging.ClearProviders();
        await using var map = mapBuilder.Build(); map.Urls.Add("http://127.0.0.1:0");
        var mapFails = false;
        map.MapGet("/search", () => mapFails ? Microsoft.AspNetCore.Http.Results.StatusCode(503) : Microsoft.AspNetCore.Http.Results.Json(new[] {
            new { lat="7.58125",lon="125.1258",display_name="Wrong fixture venue",addresstype="building",place_rank=30,address=new { country_code="ph" } },
            new { lat="14.58125", lon="121.1258",display_name="Fixture venue",addresstype="building",place_rank=30,address=new { country_code="ph" } },
            new { lat="14.90000", lon="121.1258",display_name="Paid fixture venue",addresstype="building",place_rank=30,address=new { country_code="ph" } }
        }));
        map.MapGet("/reverse", (Microsoft.AspNetCore.Http.HttpRequest request) => mapFails
            ? Microsoft.AspNetCore.Http.Results.StatusCode(503)
            : Microsoft.AspNetCore.Http.Results.Json(new {
                lat=request.Query["lat"].ToString(), lon=request.Query["lon"].ToString(),
                display_name="Verified synthetic pin", addresstype=request.Query["lat"].ToString().StartsWith("14.701",StringComparison.Ordinal) ? "road" : "building", place_rank=30,
                address=new { country_code="ph" }
            }));
        await map.StartAsync();
        var mapUrl = new Uri(map.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        try
        {
            Check(Environment.Version.Major == 10, "Integration process runs on .NET 10");
            await RecoveryRegressionTests.SchemaAsync(connection,smtp.Port,mapUrl,root,Check,retainedFullSql);
            await db.Database.MigrateAsync();
            Check(!(await db.Database.GetPendingMigrationsAsync()).Any(), "Entire EF migration chain applies to an empty isolated SQL database");
            var script = db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
            await db.Database.OpenConnectionAsync();
            try {
                for(var pass=0;pass<2;pass++) foreach(var batch in Regex.Split(script,@"^\s*GO\s*$",RegexOptions.Multiline|RegexOptions.IgnoreCase))
                    if(!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
            } finally {await db.Database.CloseConnectionAsync();}
            Check(!(await db.Database.GetPendingMigrationsAsync()).Any(),"Generated forward idempotent SQL script executes twice without schema drift");
            await using var factory = new ReleaseFactory(connection, smtp.Port, mapUrl, root);
            using var scope = factory.Services.CreateScope();
            using (var healthClient = factory.CreateClient())
            using (var health = await healthClient.GetAsync("/health"))
                Check(health.StatusCode == HttpStatusCode.OK && (await health.Content.ReadAsStringAsync()).Trim() == "Healthy",
                    "Real SQL health endpoint reports healthy after isolated schema validation");
            await IdentitySeeder.SeedAsync(scope.ServiceProvider);
            var users = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
            var passwords = new Dictionary<string,string>();
            foreach (var role in ApplicationRoles.All)
            {
                var user = new ApplicationUser { UserName=role.ToLowerInvariant()+"@example.test", Email=role.ToLowerInvariant()+"@example.test", FullName="Isolated "+role, EmailConfirmed=true, PhoneNumber="09123456789" };
                passwords[role] = Password();
                Check((await users.CreateAsync(user,passwords[role])).Succeeded && (await users.AddToRoleAsync(user,role)).Succeeded, "Provision generated test " + role);
            }
            var package = new Service {Name="Release fixture",Price=10000,DurationInHours=1}; db.Services.Add(package); await db.SaveChangesAsync();
            using var client = await Login(factory,"Client",passwords["Client"]);
            using var staff = await Login(factory,"Staff",passwords["Staff"]);
            using var owner = await Login(factory,"Owner",passwords["Owner"]);
            var otherPassword=Password();
            var otherUser=new ApplicationUser{UserName="otherclient@example.test",Email="otherclient@example.test",EmailConfirmed=true,FullName="Other isolated Client",PhoneNumber="09123456789"};
            Check((await users.CreateAsync(otherUser,otherPassword)).Succeeded&&(await users.AddToRoleAsync(otherUser,"Client")).Succeeded,"Provision unrelated Client with generated credentials");
            using var otherClient=await Login(factory,"OtherClient",otherPassword);
            foreach(var pair in new[]{(client,"/Bookings/MyBookings"),(staff,"/Dashboard/Staff"),(owner,"/Dashboard/Owner")})
                Check((await pair.Item1.GetAsync(pair.Item2)).StatusCode==HttpStatusCode.OK,"Real cookie opens "+pair.Item2);
            const string legacyClientDashboard = "/Bookings/Dashboard";
            using (var legacy = await client.GetAsync(legacyClientDashboard))
                Check(legacy.StatusCode == HttpStatusCode.Redirect && legacy.Headers.Location?.OriginalString == "/Bookings/MyBookings",
                    "Authenticated Client bookmark redirects to My Bookings");
            foreach (var internalUser in new[] { staff, owner })
            {
                using var forbidden = await internalUser.GetAsync(legacyClientDashboard);
                Check(forbidden.StatusCode == HttpStatusCode.Redirect && forbidden.Headers.Location?.OriginalString.Contains("/Account/AccessDenied") == true,
                    "Internal role is denied the legacy Client route");
            }
            using (var guest = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
            using (var challenge = await guest.GetAsync(legacyClientDashboard))
                Check(challenge.StatusCode == HttpStatusCode.Redirect && challenge.Headers.Location?.OriginalString.Contains("/Account/Login") == true,
                    "Legacy Client bookmark challenges anonymous requests");
            var myBookingsHtml = await client.GetStringAsync("/Bookings/MyBookings");
            Check(myBookingsHtml.Contains("href=\"/Bookings/CreateStepOne\"") && myBookingsHtml.Contains("Book an Event")
                && !myBookingsHtml.Contains(legacyClientDashboard) && !myBookingsHtml.Contains("client-dashboard.js"),
                "My Bookings offers booking creation and omits retired dashboard dependencies");
            var clientToken=await GetToken(client,"/Account/Login");
            var staffToken=await GetToken(staff,"/Dashboard/Staff");
            var ownerToken=await GetToken(owner,"/Dashboard/Owner");
            if(isolatedVenueOnly)
            {
                var venueToken=await GetToken(otherClient,"/Account/Login");
                await AutomaticVenueServiceabilityHttpChecks.RunAsync(otherClient,db,venueToken,package.Id,Check,fail=>mapFails=fail);
                await LegacyVenueAttestationHttpChecks.RunAsync(staff,client,db,staffToken,clientToken,Check);
                Console.WriteLine("SUCCESS: isolated automatic venue and payment checks passed.");
                return;
            }
            await OwnerFinancialQueueStagingChecks.EmptyAsync(owner,staff,client,Check);
            await OwnerCalendarLimitHttpChecks.RunAsync(owner,staff,client,ownerToken,db,Check);
            await OwnerPersonnelAccountsHttpChecks.RunAsync(owner,staff,client,scope.ServiceProvider,db,Check);
            await OwnerProfileCleanupHttpChecks.RunAsync(owner,staff,client,ownerToken,Check);
            await OwnerBusinessActivityHttpChecks.RunAsync(owner,staff,client,db,Check);
            await OwnerArchivesHttpChecks.RunAsync(owner,staff,client,db,Check);
            await OwnerFinancialSummaryHttpChecks.RunAsync(owner,staff,client,db,Check);
            using (var support = await Post(client,"/Communications/StartSupport",clientToken))
                Check(support.StatusCode==HttpStatusCode.Redirect,"Client starts support through authenticated anti-forgery POST");
            var supportId=await db.Conversations.Where(c=>c.ConversationType==ConversationTypes.ClientSupport).Select(c=>c.Id).SingleAsync();
            var chatToken=await GetToken(client,"/Communications/Index?id="+supportId);
            using (var send = new HttpRequestMessage(HttpMethod.Post,"/Communications/SendMessage")) {
                send.Headers.Add("X-Requested-With","XMLHttpRequest");
                send.Content=new FormUrlEncodedContent(new Dictionary<string,string> {["conversationId"]=supportId.ToString(),["messageContent"]="Client fixture question",["requestType"]="Payment Concern",["actionLink"]="/Reports",["__RequestVerificationToken"]=chatToken});
                using var response=await client.SendAsync(send);
                Check(response.StatusCode==HttpStatusCode.OK && (await response.Content.ReadAsStringAsync()).Contains("\"ok\":true"),"Actual AJAX message endpoint accepts client message");
            }
            Check(await db.Messages.AnyAsync(m=>m.ConversationId==supportId&&m.MessageContent=="Client fixture question"&&m.MessageType==MessageTypes.Text&&m.ActionLink==null),"SQL persists client message without forged operational privileges");
            using (var unread=await staff.GetAsync("/Communications/UnreadCount"))
                Check((await unread.Content.ReadAsStringAsync()).Contains("\"count\":1"),"Staff sees an unread conversation after client sends");
            using (var reply=await Post(staff,"/Communications/SendMessage",staffToken,("conversationId",supportId.ToString()),("messageContent","Staff fixture reply")))
                Check(reply.StatusCode==HttpStatusCode.Redirect,"Staff reply persists through the existing endpoint");
            using (var inbox=await client.GetAsync("/Communications/Index?view=inbox")) {
                var html=await inbox.Content.ReadAsStringAsync();
                Check(inbox.StatusCode==HttpStatusCode.OK&&!html.Contains("id=\"commComposer\"")&&html.Contains("data-conversation-id=\"0\"")&&html.Contains("comm-workspace")&&html.Contains("Select a conversation")&&html.Contains("comm-conversation-list"),"Client inbox shows conversations without automatically opening a thread");
            }
            using (var unread=await client.GetAsync("/Communications/UnreadCount"))
                Check((await unread.Content.ReadAsStringAsync()).Contains("\"count\":1"),"Opening the inbox preserves an unread staff reply");
            using (var received=await client.GetAsync("/Communications/MessagesSince?id="+supportId)) {
                var json=await received.Content.ReadAsStringAsync();
                Check(received.StatusCode==HttpStatusCode.OK&&json.Contains("Client fixture question")&&json.Contains("Staff fixture reply"),"Client polling receives persisted messages from both participants");
            }
            using (var deniedChat=await otherClient.GetAsync("/Communications/MessagesSince?id="+supportId))
                Check(deniedChat.StatusCode==HttpStatusCode.Forbidden||deniedChat.StatusCode==HttpStatusCode.Redirect,"Unrelated client cannot poll private conversation");
            var otherChatToken=await GetToken(otherClient,"/Account/Login");
            using (var deniedSend=await Post(otherClient,"/Communications/SendMessage",otherChatToken,("conversationId",supportId.ToString()),("messageContent","Not a participant")))
                Check(deniedSend.StatusCode==HttpStatusCode.Forbidden||deniedSend.StatusCode==HttpStatusCode.Redirect,"Unrelated client cannot send into private conversation");
            using (var noCsrf=await client.PostAsync("/Communications/SendMessage",new FormUrlEncodedContent(new Dictionary<string,string>{{"conversationId",supportId.ToString()},{"messageContent","Missing token"}})))
                Check(noCsrf.StatusCode==HttpStatusCode.BadRequest,"Message sending still requires anti-forgery token");
            foreach(var denied in new[]{client,staff}) {
                using var response=await Post(denied,"/Payments/Verify/1",clientToken);
                Check(response.StatusCode==HttpStatusCode.Redirect && response.Headers.Location!.ToString().Contains("AccessDenied"),"Real cookie cannot bypass Owner-only payment verification");
            }
            var date=DateTime.Today.AddDays(40).ToString("yyyy-MM-dd");
            (string,string)[] bookingFields=[("EventType","Company Events"),("Motif","Blue"),("PartyTheme","Corporate"),("EventDate",date),("StartTime","09:00:00"),
                ("PartyVenue","Fixture venue"),("PaxCount","25"),("ContactPerson","Fixture Client"),("ContactNumber","09123456789"),("ServiceId",package.Id.ToString()),
                ("AcceptTerms","true"),("AcceptedTermsVersion","2026-12-03-v4"),("FinalPrice","0.01"),("TravelFee","-99999"),("VenueLatitude","14.58125"),("VenueLongitude","121.1258"),("VenueSelectionMethod","Search"),("CustomerConfirmedLocation","true")];
            using(var response=await Post(client,"/Bookings/SubmitBooking",clientToken,bookingFields)) Check(response.StatusCode==HttpStatusCode.Redirect,"Client booking submitted over authenticated HTTP");
            var booking=await db.Bookings.AsNoTracking().SingleAsync();
            Check(booking.FinalPrice==10000 && booking.TravelFee==0 && booking.VenueLatitude==14.58125
                && booking.VenueLongitude==121.1258 && booking.TravelFeeStatus==VenueLocationPolicy.Calculated,
                "Exact selected geocoder result wins over earlier incorrect suggestions; server validates price and coordinates");
            using(var response=await Post(staff,$"/Bookings/Approve/{booking.Id}",staffToken)) Check(response.StatusCode==HttpStatusCode.Redirect,"Staff approval HTTP completes");
            Check(await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==booking.Id&&b.Status==BookingStatus.AwaitingDownpayment),"Staff approval persists awaiting-downpayment status");
            using(var contextPage=await client.GetAsync($"/Payments/Upload?bookingId={booking.Id}")) {
                var html=await contextPage.Content.ReadAsStringAsync();var payload=Regex.Match(html,"id=\"clientBookingContext\">(.*?)</script>",RegexOptions.Singleline).Groups[1].Value;
                using var doc=System.Text.Json.JsonDocument.Parse(payload);var row=doc.RootElement.EnumerateArray().Single();
                Check(row.GetProperty("Id").GetInt32()==booking.Id&&row.GetProperty("Balance").GetDecimal()==10000m&&row.GetProperty("Verified").GetDecimal()==0m,"Concierge presentation reads authoritative own-booking financial values");
                Check(row.GetProperty("PaymentOptions").EnumerateArray().Select(o=>(o.GetProperty("Key").GetString()!,o.GetProperty("Amount").GetDecimal())).SequenceEqual(new[]{("Minimum",2000m),("Half",5000m),("Full",10000m)}),"Payment choice amounts are serialized from server-calculated options");
            }
            using(var contextPage=await otherClient.GetAsync($"/Payments/Upload?bookingId={booking.Id}"))Check(!(await contextPage.Content.ReadAsStringAsync()).Contains("id=\"clientBookingContext\""),"Concierge payment metadata does not expose an unrelated booking");
            using(var unavailable=await client.GetAsync($"/RescheduleRequests/Create?bookingId={booking.Id}"))Check(!(await unavailable.Content.ReadAsStringAsync()).Contains("id=\"clientBookingContext\""),"Unconfirmed booking cannot expose eligible reschedule metadata");
            using(var contextPage=await otherClient.GetAsync($"/RescheduleRequests/Create?bookingId={booking.Id}"))Check(!(await contextPage.Content.ReadAsStringAsync()).Contains("id=\"clientBookingContext\""),"Concierge schedule metadata does not expose an unrelated booking");
            var png=await File.ReadAllBytesAsync("tests/ReleaseIntegration/Fixtures/payment.png");
            async Task<HttpResponseMessage> Upload(string option, int expectedLatestPaymentId = 0, decimal forgedAmount = 99999m) {
                var form=new MultipartFormDataContent(); form.Add(new StringContent(clientToken),"__RequestVerificationToken");
                form.Add(new StringContent(expectedLatestPaymentId.ToString()),"ExpectedLatestPaymentId");form.Add(new StringContent("true"),"AcknowledgesPaymentTerms");
                form.Add(new StringContent(booking.Id.ToString()),"BookingId");form.Add(new StringContent(forgedAmount.ToString(System.Globalization.CultureInfo.InvariantCulture)),"Amount");form.Add(new StringContent(option),"PaymentOption");form.Add(new StringContent("GCash"),"PaymentMethod");
                var image=new ByteArrayContent(png);image.Headers.ContentType=new("image/png");form.Add(image,"ProofImage","proof.png");
                return await client.PostAsync("/Payments/Upload",form);
            }
            using(var response=await Upload("Invalid",forgedAmount:1000m)) Check(response.StatusCode==HttpStatusCode.OK && !await db.Payments.AnyAsync(),"Server rejects an invalid payment option and ignores a below-minimum forged amount");
            using(var response=await Upload("Minimum",forgedAmount:99999m)) Check(response.StatusCode==HttpStatusCode.Redirect,"Real multipart proof upload succeeds using a server-selected minimum option");
            var payment=await db.Payments.AsNoTracking().SingleAsync();
            Check(payment.Amount==2000m,"Browser-posted amount cannot override the selected server-calculated minimum");
            Check(File.Exists(Path.Combine(root,"financial-proofs",payment.ProofImagePath.Replace('/',Path.DirectorySeparatorChar))),"Uploaded proof resides in configured private storage");
            Check(await db.OcrVerifications.AnyAsync(x=>x.PaymentId==payment.Id && x.ProcessingError==null && x.ExtractedAmount==2000),"Actual native OCR extracts PHP 2,000 from the generated receipt");
            using(var response=await otherClient.GetAsync($"/Bookings/Details/{booking.Id}")) Check(response.StatusCode==HttpStatusCode.NotFound,"Unrelated real Client cookie cannot read another booking by direct ID");
            using(var response=await otherClient.GetAsync($"/Payments/PaymentProof/{payment.Id}")) Check(response.StatusCode==HttpStatusCode.Redirect&&response.Headers.Location!.ToString().Contains("AccessDenied"),"Unrelated real Client cookie cannot read another client's financial proof");
            using(var proof=await client.GetAsync($"/Payments/PaymentProof/{payment.Id}")) Check(proof.StatusCode==HttpStatusCode.OK && proof.Headers.CacheControl?.NoStore==true,"Own proof served through protected noncached HTTP route");
            using(var proof=await owner.GetAsync($"/Payments/PaymentProof/{payment.Id}")) Check(proof.StatusCode==HttpStatusCode.OK && proof.Headers.CacheControl?.NoStore==true && (await proof.Content.ReadAsByteArrayAsync()).SequenceEqual(png),"Real Owner cookie reads exact original private proof bytes through protected HTTP route");
            using(var proof=await staff.GetAsync($"/Payments/PaymentProof/{payment.Id}")) Check(proof.StatusCode==HttpStatusCode.Redirect,"Staff cookie denied private financial proof");
            Check(payment.ExpectedAmountAtUpload==2000m,"Selected payment amount is preserved separately from OCR and later Owner-confirmed amount");
            await OwnerFinancialQueueStagingChecks.PaymentPendingAsync(owner,db,payment.Id,booking.Id,Check);
            await OwnerUnifiedBookingDetailsHttpChecks.PaymentReviewAsync(owner,staff,client,db,booking.Id,payment.Id,Check);
            using(var reanalysis=await Post(owner,$"/Payments/ReanalyzeProof/{payment.Id}",ownerToken))
                Check(reanalysis.StatusCode==HttpStatusCode.NotFound,"Retired manual OCR reanalysis route cannot be invoked");
            using(var retiredReject=await Post(owner,$"/Payments/Reject/{payment.Id}",ownerToken,("rejectionReason","Retired page action")))
                Check(retiredReject.StatusCode==HttpStatusCode.NotFound,"Retired Reject Payment route cannot be invoked");
            Check(await db.OcrVerifications.CountAsync(o=>o.PaymentId==payment.Id&&o.VerificationPurpose==OcrVerificationPurposes.PaymentProof)==1
                && await db.Payments.AnyAsync(p=>p.Id==payment.Id&&p.Status==PaymentStatus.Pending&&p.Amount==2000m),
                "Original automatic OCR result stays preserved and retired routes cannot credit or reject funds");
            using(var invalidCorrection=await Post(owner,$"/Payments/Verify/{payment.Id}",ownerToken,("verifiedAmount","3500")))
                Check(invalidCorrection.StatusCode==HttpStatusCode.Redirect&&await db.Payments.AnyAsync(p=>p.Id==payment.Id&&p.Status==PaymentStatus.Pending),
                    "Unexplained change from PHP 2,000 to PHP 3,500 cannot approve or credit payment");
            using(var response=await Post(owner,$"/Payments/Verify/{payment.Id}",ownerToken,
                ("verifiedAmount","2000"),("correctedReference","OWNER-CORRECTED-REF-123456"),
                ("amountCorrectionReason","Owner cross-checked the transfer reference against provider records.")))
                Check(response.StatusCode==HttpStatusCode.Redirect,"Owner may correct OCR reference with a documented reason during manual approval");
            Check(await db.Payments.AnyAsync(p=>p.Id==payment.Id&&p.TransactionReference=="OWNER-CORRECTED-REF-123456"
                &&p.ExpectedAmountAtUpload==2000m&&p.Amount==2000m),
                "Correction preserves original expected amount and Owner confirmed financial ledger");
            Check(await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==booking.Id&&b.Status==BookingStatus.Confirmed),"Verified downpayment confirms booking in SQL");
            await OwnerUnifiedBookingDetailsHttpChecks.ConfirmedAsync(owner,staff,client,db,booking.Id,payment.Id,Check);
            await OwnerConfirmedBookingEditHttpChecks.RunAsync(owner,staff,client,db,Check);
            using(var contextPage=await client.GetAsync($"/RescheduleRequests/Create?bookingId={booking.Id}")) {
                var html=await contextPage.Content.ReadAsStringAsync();var payload=Regex.Match(html,"id=\"clientBookingContext\">(.*?)</script>",RegexOptions.Singleline).Groups[1].Value;
                using var doc=System.Text.Json.JsonDocument.Parse(payload);var row=doc.RootElement.EnumerateArray().Single();
                Check(row.GetProperty("DurationHours").GetDouble()==(booking.EndTime-booking.StartTime).TotalHours&&row.GetProperty("Start").GetString()=="09:00","Concierge calendar receives actual own-booking duration and current time");
            }

            var finance=await new PaymentFinancialService(db).GetSummaryAsync(booking.Id);
            Check(finance.TotalVerifiedPayments==2000 && finance.RemainingBalance==8000,"Verified downpayment reduces outstanding balance exactly once");
            using(var response=await Post(owner,$"/Payments/Verify/{payment.Id}",ownerToken)) Check(response.StatusCode==HttpStatusCode.Redirect,"Duplicate verification safely redirects");
            Check((await new PaymentFinancialService(db).GetSummaryAsync(booking.Id)).TotalVerifiedPayments==2000,"Duplicate request does not reapply money");
            Check(await db.EmailOutboxMessages.CountAsync(x=>x.EventKey=="payment-verified:"+payment.Id)==1,"Committed verification atomically queues one confirmation email");
            Check((await db.Payments.AsNoTracking().SingleAsync(p=>p.Id==payment.Id)).InitialVerificationAtUtc.HasValue,"Owner verification records the immutable UTC window anchor");
            using(var response=await Upload("Minimum",expectedLatestPaymentId:payment.Id)) Check(response.StatusCode==HttpStatusCode.OK&&await db.Payments.CountAsync(p=>p.BookingId==booking.Id)==1,"Direct Client upload remains locked after initial payment verification despite an outstanding balance");
            using(var history=await owner.GetAsync($"/Payments/ProofHistory/{payment.Id}")) Check(history.StatusCode==HttpStatusCode.OK,"Owner can inspect retained private payment proof history");
            using(var deniedHistory=await staff.GetAsync($"/Payments/ProofHistory/{payment.Id}")) Check(deniedHistory.StatusCode==HttpStatusCode.Redirect,"Staff cannot inspect Owner-only financial proof history");
            var originalSchedule = await db.Bookings.AsNoTracking().SingleAsync(b => b.Id == booking.Id);
            string ReschedulePreview(DateTime date, string time) => $"/RescheduleRequests/CheckRescheduleSchedule?bookingId={booking.Id}&date={date:yyyy-MM-dd}&startTime={time}";
            using(var deniedPreview=await otherClient.GetAsync(ReschedulePreview(originalSchedule.EventDate,"11:00")))
                Check(deniedPreview.StatusCode==HttpStatusCode.NotFound,"Reschedule preview rejects another Client's booking");
            using(var deniedDate=await otherClient.GetAsync($"/RescheduleRequests/CheckRescheduleDateAvailability?date={originalSchedule.EventDate:yyyy-MM-dd}&bookingId={booking.Id}"))
                Check(deniedDate.StatusCode==HttpStatusCode.NotFound,"Reschedule date endpoint rejects another Client's exclusion");
            using(var deniedRange=await otherClient.GetAsync($"/RescheduleRequests/GetUnavailableTimeRanges?date={originalSchedule.EventDate:yyyy-MM-dd}&excludeBookingId={booking.Id}"))
                Check(deniedRange.StatusCode==HttpStatusCode.NotFound,"Reschedule range endpoint rejects another Client's exclusion");
            using(var unchanged=System.Text.Json.JsonDocument.Parse(await client.GetStringAsync(ReschedulePreview(originalSchedule.EventDate,originalSchedule.StartTime.ToString("HH:mm")))))
                Check(!unchanged.RootElement.GetProperty("isAvailable").GetBoolean(),"Reschedule preview rejects unchanged date and time");
            var proposedDate=DateTime.Today.AddDays(45);
            using(var preview=System.Text.Json.JsonDocument.Parse(await client.GetStringAsync(ReschedulePreview(proposedDate,"11:00"))))
                Check(preview.RootElement.GetProperty("isAvailable").GetBoolean()
                    && preview.RootElement.GetProperty("requestedEnd").GetString()==proposedDate.AddHours(11).Add(originalSchedule.EndTime-originalSchedule.StartTime).ToString("yyyy-MM-dd HH:mm"),"Reschedule preview returns historical duration and full end time");
            using(var same=await Post(client,"/RescheduleRequests/Create",clientToken,("BookingId",booking.Id.ToString()),("RequestedDate",originalSchedule.EventDate.ToString("yyyy-MM-dd")),("RequestedStartTime",originalSchedule.StartTime.ToString("HH:mm:ss")),("Reason","Synthetic unchanged schedule")))
                Check(same.StatusCode==HttpStatusCode.OK && !await db.RescheduleRequests.AnyAsync(),"Direct unchanged reschedule POST cannot create a request");
            using(var response=await Post(client,"/RescheduleRequests/Create",clientToken,("BookingId",booking.Id.ToString()),("RequestedDate",DateTime.Today.AddDays(45).ToString("yyyy-MM-dd")),("RequestedStartTime","11:00:00"),("Reason","Isolated schedule test")))
                Check(response.StatusCode==HttpStatusCode.Redirect,"Client reschedule request persists through HTTP");
            var reschedule=await db.RescheduleRequests.AsNoTracking().SingleAsync();
            Check(reschedule.RequestedEndTime-reschedule.RequestedStartTime==originalSchedule.EndTime-originalSchedule.StartTime,"Persisted reschedule preserves historical booking duration");
            Check((await db.Bookings.AsNoTracking().SingleAsync()).StartTime==originalSchedule.StartTime,"Pending reschedule preserves original reserved time");
            var requestHistory=await client.GetStringAsync("/RescheduleRequests/MyRequests");
            Check(requestHistory.Contains("Request history") && requestHistory.Contains("Isolated schedule test"),"Client sees persisted reschedule request history");
            await db.RescheduleRequests.Where(r=>r.Id==reschedule.Id).ExecuteUpdateAsync(set=>set.SetProperty(r=>r.OriginalStartTime,(DateTime?)originalSchedule.StartTime.AddMinutes(-10)));
            using(var staleApproval=await Post(staff,$"/RescheduleRequests/Approve/{reschedule.Id}",staffToken))
                Check(staleApproval.StatusCode==HttpStatusCode.Redirect && await db.RescheduleRequests.AsNoTracking().AnyAsync(r=>r.Id==reschedule.Id&&r.Status==RescheduleRequestStatus.Pending)
                    && await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==booking.Id&&b.StartTime==originalSchedule.StartTime),"Stale reschedule cannot change the live booking through direct approval");
            await db.RescheduleRequests.Where(r=>r.Id==reschedule.Id).ExecuteUpdateAsync(set=>set.SetProperty(r=>r.OriginalStartTime,(DateTime?)originalSchedule.StartTime));
            using(var response=await Post(staff,$"/RescheduleRequests/Approve/{reschedule.Id}",staffToken)) Check(response.StatusCode==HttpStatusCode.Redirect,"Staff processes real reschedule request");
            Check((await db.Bookings.AsNoTracking().SingleAsync()).StartTime==reschedule.RequestedStartTime,"Rescheduling updates the single calendar/upcoming schedule record");
            var paymentForBoundary=await db.Payments.SingleAsync(p=>p.Id==payment.Id);
            paymentForBoundary.InitialVerificationAtUtc=DateTime.UtcNow.AddHours(-24);
            await db.SaveChangesAsync();
            using(var exactBoundary=await Post(client,$"/Bookings/Cancel",clientToken,("id",booking.Id.ToString())))
                Check(exactBoundary.StatusCode==HttpStatusCode.Redirect&&await db.Bookings.AnyAsync(b=>b.Id==booking.Id&&b.Status==BookingStatus.Confirmed),"Client cancellation POST is rejected at the exact 24-hour boundary");
            // Isolated synthetic evidence: a verified payment alone must not bypass a provisional claim.
            paymentForBoundary.InitialVerificationAtUtc=DateTime.UtcNow.AddHours(-23);
            await db.SaveChangesAsync();
            using(var page=await client.GetAsync($"/Bookings/Cancel?id={booking.Id}"))
                Check(page.StatusCode==HttpStatusCode.OK && (await page.Content.ReadAsStringAsync()).Contains("Cancel Booking"),"Client cancellation GET renders without a mutation transaction");
            using(var page=await otherClient.GetAsync($"/Bookings/Cancel?id={booking.Id}"))
                Check(page.StatusCode==HttpStatusCode.NotFound,"Unrelated Client cannot open cancellation form");
            var claimForCancellation=new PaymentPriorityClaim { PaymentId=payment.Id, ReceiptAcceptedAtUtc=DateTime.UtcNow, AcceptedProofSha256=new string('a',64) };
            db.PaymentPriorityClaims.Add(claimForCancellation);
            await db.SaveChangesAsync();
            using(var page=await client.GetAsync($"/Bookings/Cancel?id={booking.Id}"))
                Check(page.StatusCode==HttpStatusCode.Redirect,"Unallocated claim blocks cancellation form without throwing");
            using(var blockedCancel=await Post(client,"/Bookings/Cancel",clientToken,("id",booking.Id.ToString())))
                Check(blockedCancel.StatusCode==HttpStatusCode.Redirect
                    && await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==booking.Id&&b.Status==BookingStatus.Confirmed&&!b.RefundEligible)
                    && await db.PaymentPriorityClaims.AsNoTracking().AnyAsync(c=>c.PaymentId==payment.Id&&c.Allocation==PaymentClaimAllocation.Pending),"Unallocated claim blocks direct cancellation POST under locks without mutating booking or claim");
            claimForCancellation.Allocation=PaymentClaimAllocation.Resolution;
            claimForCancellation.AllocationReason="Synthetic regression resolution";
            claimForCancellation.AllocatedAtUtc=DateTime.UtcNow;
            await db.SaveChangesAsync();
            using(var page=await client.GetAsync($"/Bookings/Cancel?id={booking.Id}"))
                Check(page.StatusCode==HttpStatusCode.OK && (await page.Content.ReadAsStringAsync()).Contains("Cancel Booking"),"Resolved claim does not block otherwise eligible cancellation form");
            paymentForBoundary.InitialVerificationAtUtc=DateTime.UtcNow.AddHours(-23).AddMinutes(-59);
            await db.SaveChangesAsync();
            using(var cancel=await Post(client,"/Bookings/Cancel",clientToken,("id",booking.Id.ToString())))
                Check(cancel.StatusCode==HttpStatusCode.Redirect && cancel.Headers.Location?.OriginalString == $"/Payments/RequestRefund?bookingId={booking.Id}",
                    "Client cancellation within the verified 24-hour window redirects to the booking refund form");
            Check(await db.Bookings.AnyAsync(b=>b.Id==booking.Id&&b.Status==BookingStatus.Cancelled&&b.RefundEligible&&b.RefundEligibilityReason=="ClientCancellationWithin24Hours"),"Client cancellation and system refund eligibility are recorded together");
            var refundToken=await GetToken(client,$"/Payments/RequestRefund?bookingId={booking.Id}");
            using(var refundForm=new FormUrlEncodedContent(new Dictionary<string,string>{{"PaymentId",payment.Id.ToString()},{"GCashAccountName","Isolated Client"},{"GCashNumber","09123456789"},{"RefundAcknowledged","true"},{"__RequestVerificationToken",refundToken}}))
            using(var response=await client.PostAsync("/Payments/RequestRefund",refundForm)) Check(response.StatusCode==HttpStatusCode.Redirect,"Client requests review for the verified payment linked to the recorded cancellation");
            var refund=await db.RefundRequests.AsNoTracking().SingleAsync();
            Check(refund.EligibilityReason=="ClientCancellationWithin24Hours"&&refund.Amount==payment.Amount&&refund.OriginalPaymentId==payment.Id,"Refund amount and reason come from the verified eligible payment record");
            await OwnerFinancialQueueStagingChecks.RefundPendingAsync(owner,db,refund.Id,booking.Id,Check);
            using(var response=await Post(owner,$"/Payments/ApproveRefund/{refund.Id}",ownerToken)) Check(response.StatusCode==HttpStatusCode.Redirect,"Owner approves only the verified eligible receipt over HTTP");
            using(var form=new MultipartFormDataContent()) {
                form.Add(new StringContent(ownerToken),"__RequestVerificationToken");
                var image=new ByteArrayContent(png);image.Headers.ContentType=new("image/png");form.Add(image,"refundProofImage","confirmation.png");
                using var response=await owner.PostAsync($"/Payments/UploadRefundProof/{refund.Id}",form);
                Check(response.StatusCode==HttpStatusCode.Redirect,"Owner uploads private refund completion proof");
            }
            using(var response=await Post(owner,$"/Payments/MarkAsRefunded/{refund.Id}",ownerToken)) Check(response.StatusCode==HttpStatusCode.Redirect,"Owner completes reviewed refund over HTTP");
            var completed=await db.RefundRequests.AsNoTracking().SingleAsync(x=>x.Id==refund.Id);
            Check(completed.Status==RefundStatus.Refunded&&completed.ApprovedAmount==2000&&completed.RefundCompletedAt!=null,"Refund amount, final status and audit timestamps persist");
            await OwnerFinancialQueueStagingChecks.RefundCompletedAsync(owner,refund.Id,Check);
            await OwnerUiRound2HttpChecks.RunAsync(owner,staff,client,db,booking.Id,payment.Id,refund.Id,Check);
            using(var response=await Post(owner,$"/Payments/MarkAsRefunded/{refund.Id}",ownerToken)) Check(response.StatusCode==HttpStatusCode.Redirect,"Duplicate refund completion safely redirects");
            Check((await db.RefundRequests.AsNoTracking().SingleAsync(x=>x.Id==refund.Id)).RefundCompletedAt==completed.RefundCompletedAt,"Duplicate refund does not change original completion");
            var requestDate=DateTime.Today.AddDays(90);
            var reviewBooking=new Booking {ClientId=booking.ClientId,ApplicationUserId=booking.ApplicationUserId,ServiceId=package.Id,PackageName=package.Name,
                EventType="Birthday",PartyVenue="Cancellation review fixture",ContactPerson="Fixture Client",ContactNumber="09123456789",EventDate=requestDate,
                StartTime=requestDate.AddHours(10),EndTime=requestDate.AddHours(12),FinalPrice=10000m,BasePrice=10000m,RequiredDownpayment=2000m,Status=BookingStatus.Confirmed};
            db.Bookings.Add(reviewBooking);await db.SaveChangesAsync();
            var reviewPayment=new Payment {BookingId=reviewBooking.Id,Amount=2000m,ProofImagePath=payment.ProofImagePath,PaymentMethod="GCash",Status=PaymentStatus.Verified,
                UploadedAt=DateTime.Now.AddDays(-2),VerifiedAt=DateTime.Now.AddDays(-2),InitialVerificationAtUtc=DateTime.UtcNow.AddHours(-25)};
            db.Payments.Add(reviewPayment);await db.SaveChangesAsync();
            var reviewClientToken=await GetToken(client,$"/Bookings/Details/{reviewBooking.Id}");
            using(var request=await Post(client,"/Communications/RequestBookingCancellation",reviewClientToken,("bookingId",reviewBooking.Id.ToString()),("reason","Client has a documented venue conflict.")))
                Check(request.StatusCode==HttpStatusCode.Redirect&&await db.Messages.AnyAsync(m=>db.Bookings.Any(b=>b.Id==reviewBooking.Id&&b.CancellationRequestMessageId==m.Id)&&m.MessageContent.Contains("documented venue conflict")),"Client cancellation after 24 hours becomes a private linked booking message");
            using(var forgedRequest=await Post(otherClient,"/Communications/RequestBookingCancellation",otherChatToken,("bookingId",reviewBooking.Id.ToString()),("reason","Not the booking owner")))
                Check(forgedRequest.StatusCode==HttpStatusCode.NotFound,"Unrelated Client cannot submit cancellation request for another booking");
            using(var staffDetails=await staff.GetAsync($"/Bookings/Details/{reviewBooking.Id}"))
                Check(staffDetails.StatusCode==HttpStatusCode.OK&&(await staffDetails.Content.ReadAsStringAsync()).Contains("Client cancellation review"),"Staff can review the authorized, linked Client cancellation request");
            using(var shortReason=await Post(staff,$"/Bookings/CancelAfterReview",staffToken,("id",reviewBooking.Id.ToString()),("reason","No")))
                Check(shortReason.StatusCode==HttpStatusCode.Redirect&&await db.Bookings.AnyAsync(b=>b.Id==reviewBooking.Id&&b.Status==BookingStatus.Confirmed),"Staff cannot cancel without a meaningful recorded decision reason");
            using(var staffCancel=await Post(staff,"/Bookings/CancelAfterReview",staffToken,("id",reviewBooking.Id.ToString()),("reason","Venue conflict was reviewed and the client request is valid.")))
                Check(staffCancel.StatusCode==HttpStatusCode.Redirect&&await db.Bookings.AnyAsync(b=>b.Id==reviewBooking.Id&&b.Status==BookingStatus.Cancelled&&b.RefundEligible&&b.RefundEligibilityReason=="StaffApprovedCancellation"),"Staff cancellation creates audit and Owner refund eligibility without approving payment");
            var staffRefundToken=await GetToken(client,$"/Payments/RequestRefund?bookingId={reviewBooking.Id}");
            using(var form=new FormUrlEncodedContent(new Dictionary<string,string>{{"PaymentId",reviewPayment.Id.ToString()},{"GCashAccountName","Isolated Client"},{"GCashNumber","09123456789"},{"RefundAcknowledged","true"},{"__RequestVerificationToken",staffRefundToken}}))
            using(var response=await client.PostAsync("/Payments/RequestRefund",form)) Check(response.StatusCode==HttpStatusCode.Redirect,"Client may request refund review after Staff-approved cancellation");
            var staffRefund=await db.RefundRequests.AsNoTracking().SingleAsync(r=>r.OriginalPaymentId==reviewPayment.Id);
            Check(staffRefund.EligibilityReason=="StaffApprovedCancellation"&&staffRefund.Amount==reviewPayment.Amount,"Staff cancellation refund ties to the system-approved reason and exact verified amount");
            using(var deniedApproval=await Post(staff,$"/Payments/ApproveRefund/{staffRefund.Id}",staffToken))
                Check(deniedApproval.StatusCode==HttpStatusCode.Redirect&&deniedApproval.Headers.Location!.ToString().Contains("AccessDenied")&&await db.RefundRequests.AnyAsync(r=>r.Id==staffRefund.Id&&r.Status==RefundStatus.UnderReview),"Staff cannot approve a refund created by a Staff cancellation");
            // Decisions queue mail atomically; the dispatcher alone contacts SMTP.
            var mailBeforeOutbox=smtp.Messages.Count;
            await OutboxTests(factory,smtp,connection,mailBeforeOutbox);
            await ConcurrentReschedules(db,staff,staffToken,booking,package.Id);
            await ConcurrentRefunds(db,owner,ownerToken,booking.Id);
            await IntegrityChecks(db,booking.Id,payment.Id);
            await FinancialRollback(db,connection,smtp.Port,mapUrl,root,passwords["Owner"],booking,package.Id);
            await AutomaticVenueServiceabilityHttpChecks.RunAsync(otherClient,db,otherChatToken,package.Id,Check,fail=>mapFails=fail);
            await LegacyVenueAttestationHttpChecks.RunAsync(staff,client,db,staffToken,clientToken,Check);
            var beforeManual=await db.Bookings.CountAsync();
            mapFails=true;
            var manualFields=bookingFields
                .Where(x=>x.Item1 is not ("PartyVenue" or "VenueLatitude" or "VenueLongitude"
                    or "VenueSelectionMethod" or "EventDate"))
                .Concat(new (string,string)[] {
                    ("EventDate",DateTime.Today.AddDays(62).ToString("yyyy-MM-dd")),
                    ("PartyVenue",""),
                    ("VenueSelectionMethod","Manual"),
                    ("ManualStreet","Unit 4 Maple Subdivision"),
                    ("ManualBarangay","San Isidro"),
                    ("ManualCity","Antipolo"),
                    ("ManualProvince","Rizal"),
                    ("ManualVenueName","Synthetic events hall"),
                    ("VenueDirections","Next to the community library")
                }).ToArray();
            using(var response=await Post(client,"/Bookings/SubmitBooking",clientToken,manualFields))
                Check(await db.Bookings.CountAsync()==beforeManual,
                    "New manual address request cannot bypass location verification during a geocoding outage");
            // Historical pending records predate the new rule. Seed an isolated legacy
            // fixture so Staff resolution and customer consent remain regression-tested.
            var manualDate=DateTime.Today.AddDays(62);
            var manual=new Booking {
                ClientId=booking.ClientId,ApplicationUserId=booking.ApplicationUserId,ServiceId=package.Id,
                PackageName=package.Name,BasePrice=10000m,FinalPrice=10000m,Status=BookingStatus.Pending,
                EventDate=manualDate,StartTime=manualDate.AddHours(9),EndTime=manualDate.AddHours(10),
                EventType="Company Events",Motif="Blue",PaxCount=25,ContactPerson="Fixture Client",
                ContactNumber="09123456789",PartyVenue="Synthetic events hall, Unit 4 Maple Subdivision, Brgy. San Isidro, Antipolo, Rizal",
                VenueDirections="Next to the community library",VenueSelectionMethod=VenueLocationPolicy.Manual,
                VenueVerificationStatus=VenueLocationPolicy.NeedsStaffReview,
                TravelFeeStatus=VenueLocationPolicy.PendingReview,RequiresManualReview=true,IsServiceable=true
            };
            db.Bookings.Add(manual);
            await db.SaveChangesAsync();
            Check(manual.VenueSelectionMethod==VenueLocationPolicy.Manual && manual.VenueLatitude==null
                && manual.DistanceKm==null && manual.TravelFee==0m
                && manual.TravelFeeStatus==VenueLocationPolicy.PendingReview && manual.RequiresManualReview,
                "Manual address preserves detailed venue and explicitly pending travel charge, never fake coordinates");
            Check(manual.PartyVenue.Contains("Maple Subdivision")&&manual.PartyVenue.Contains("Antipolo")
                &&manual.VenueDirections=="Next to the community library",
                "Manual address, barangay, city, province and directions preserved");
            using(var blocked=await Post(staff,$"/Bookings/Approve/{manual.Id}",staffToken))
                Check(blocked.StatusCode==HttpStatusCode.Redirect
                    &&await db.Bookings.AnyAsync(b=>b.Id==manual.Id&&b.Status==BookingStatus.Pending),
                    "Staff cannot approve an unresolved manual location for payment");
            using(var forgedFee=await Post(staff,$"/Bookings/ResolveVenue/{manual.Id}",staffToken,
                ("latitude","14.58125"),("longitude","121.1258"),
                ("confirmedTravelFee","250.00"),("reviewReason","Confirmed venue with client and adjusted travel charge.")))
                Check(forgedFee.StatusCode==HttpStatusCode.Redirect &&
                    await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==manual.Id && b.TravelFeeStatus==VenueLocationPolicy.PendingReview
                        && b.TravelFee==0m && b.VenueLatitude==null),
                    "Forged travel-fee override is rejected without changing the pending quote");
            using(var resolve=await Post(staff,$"/Bookings/ResolveVenue/{manual.Id}",staffToken,
                ("latitude","14.58125"),("longitude","121.1258"),
                ("confirmedTravelFee","0.00"),("reviewReason","Confirmed venue with client and fixed travel charge.")))
                Check(resolve.StatusCode==HttpStatusCode.Redirect,
                    "Staff submits a confirmed venue pin with the fixed travel quote");
            var quoted=await db.Bookings.AsNoTracking().SingleAsync(b=>b.Id==manual.Id);
            Check(quoted.TravelFeeStatus==VenueLocationPolicy.AwaitingCustomerAcceptance
                &&quoted.TravelFee==0m &&quoted.FinalPrice==10000m &&quoted.Status==BookingStatus.Pending
                &&quoted.VenueLatitude==14.58125 &&quoted.VenueStaffReviewedAtUtc.HasValue,
                "Staff resolution updates quote only, without allowing payment or altering event details");
            using(var blocked=await Post(staff,$"/Bookings/Approve/{manual.Id}",staffToken))
                Check(blocked.StatusCode==HttpStatusCode.Redirect &&
                    await db.Bookings.AnyAsync(b=>b.Id==manual.Id&&b.Status==BookingStatus.Pending),
                    "Staff cannot bypass customer acceptance of revised travel charge");
            using(var unrelated=await Post(otherClient,$"/Bookings/AcceptVenueQuote/{manual.Id}",otherChatToken,
                ("quotedTotal","10000"),("acceptTravelQuote","true")))
                Check(unrelated.StatusCode==HttpStatusCode.NotFound,"Unrelated client cannot accept another booking quote");
            using(var stale=await Post(client,$"/Bookings/AcceptVenueQuote/{manual.Id}",clientToken,
                ("quotedTotal","9999"),("acceptTravelQuote","true")))
                Check(stale.StatusCode==HttpStatusCode.Redirect&&
                    await db.Bookings.AnyAsync(b=>b.Id==manual.Id&&b.TravelFeeStatus==VenueLocationPolicy.AwaitingCustomerAcceptance),
                    "Stale/forged travel quote is rejected");
            using(var accept=await Post(client,$"/Bookings/AcceptVenueQuote/{manual.Id}",clientToken,
                ("quotedTotal","10000"),("acceptTravelQuote","true")))
                Check(accept.StatusCode==HttpStatusCode.Redirect&&
                    await db.Bookings.AnyAsync(b=>b.Id==manual.Id&&b.TravelFeeStatus==VenueLocationPolicy.Accepted
                        &&b.TravelQuoteAcceptedAtUtc.HasValue),
                    "Only actual customer explicitly accepts Staff-reviewed quote");
            using(var approve=await Post(staff,$"/Bookings/Approve/{manual.Id}",staffToken))
                Check(approve.StatusCode==HttpStatusCode.Redirect&&
                    await db.Bookings.AnyAsync(b=>b.Id==manual.Id&&b.Status==BookingStatus.AwaitingDownpayment),
                    "Staff may approve only after customer accepts revised quote");
            mapFails=false;
            Check(await db.Notifications.AnyAsync(x=>x.UserId==booking.ApplicationUserId),"Client receives persisted workflow notifications");
            await FeedbackFeatureTests.RunAsync(connection,smtp.Port,mapUrl,root,passwords,otherPassword,Check);
            await RecoveryRegressionTests.ChatAsync(connection,Check);
            using (var anonymousCancellation = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
                await OwnerCancellationHttpChecks.RunAsync(owner, staff, client, anonymousCancellation, db, booking, package, Check);
            using(var response=await Post(staff,"/Account/Logout",staffToken)) Check(response.StatusCode==HttpStatusCode.Redirect,"Real logout expires authentication cookie");
            using(var response=await staff.GetAsync("/Dashboard/Staff")) Check(response.StatusCode==HttpStatusCode.Redirect && response.Headers.Location!.ToString().Contains("Login"),"Logged-out cookie cannot reopen protected page");

            // A fresh application instance isolates rate-limit windows; it still uses real Identity.
            await AuthenticationRecovery(connection,smtp,mapUrl,root,passwords);
            await using(var expiredFactory=new ReleaseFactory(connection,smtp.Port,mapUrl,root,shortTicket:true)) {
                using var expired=await Login(expiredFactory,"Client",passwords["Client"]);await Task.Delay(100);
                using var response=await expired.GetAsync("/Bookings/MyBookings");
                Check(response.StatusCode==HttpStatusCode.Redirect&&response.Headers.Location!.ToString().Contains("Login"),"Expired real Identity ticket is rejected by the application");
            }
            await RestoreTests(db,connection,database,root,smtp.Port,mapUrl,passwords["Client"],retainedFullSql);
            await IndependentFindingsReview.RunAsync(retainedSql:retainedFullSql);
            var evidencePath = retainedFullSql ? $".tmp-owner-build/release-evidence-{database}.json" : ".tmp-owner-build/release-evidence.json";
            await File.WriteAllTextAsync(evidencePath,System.Text.Json.JsonSerializer.Serialize(new {
                CheckedAtUtc=DateTime.UtcNow,Runtime=Environment.Version.ToString(),Checks=checks,SourceData=retainedFullSql ? "Synthetic isolated SQL Server" : "Synthetic isolated LocalDB",
                BackupVerified=true,RestoreSeconds=restoreSeconds,NativeOcrVerified=true,EmailTransport="Loopback SMTP, not Google",
                Authentication="Actual Identity cookies and MVC pipeline via TestServer",AzureTargetSelected=false,ProviderCredentialRevoked=false,
                ProductionVerified=false,StagingVerified=false,Verdict="NOT READY FOR PRODUCTION"
            },new System.Text.Json.JsonSerializerOptions{WriteIndented=true}));
            Console.WriteLine($"SUCCESS: {checks} release integration checks passed on {Environment.Version}.");
        }
        finally
        {
            await map.StopAsync();
            if (retainedFullSql) Console.WriteLine($"RETAINED TEST DATABASE: {database} on .\\MSSQLSERVER01.");
            else {
                if(!Regex.IsMatch(database,"^AriesReleaseIntegration_[0-9a-f]{32}$")) throw new Exception("Unsafe cleanup target.");
                await db.Database.EnsureDeletedAsync();
            }
        }
    }

    static async Task OutboxTests(ReleaseFactory factory,SmtpFixture smtp,string connection,int priorMessages)
    {
        using var scope=factory.Services.CreateScope();
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var queue=scope.ServiceProvider.GetRequiredService<EmailOutbox>();
        await using(var transaction=await db.Database.BeginTransactionAsync()) { await queue.EnqueueAsync("rollback-fixture","sink@example.test","Rollback","Never sent"); await transaction.RollbackAsync(); }
        db.ChangeTracker.Clear();
        Check(!await db.EmailOutboxMessages.AnyAsync(x=>x.EventKey=="rollback-fixture"),"SQL rollback removes queued email together with transaction");
        smtp.RejectAuthentication=true;
        var sanitized=false;
        try {await scope.ServiceProvider.GetRequiredService<IEmailService>().SendEmailAsync("sink@example.test","failure fixture","Isolated body");}
        catch(EmailDeliveryException error){sanitized=error.InnerException==null&&!error.Message.Contains("fixture");}
        Check(sanitized,"SMTP provider error is replaced by a secret-free exception without a raw inner response");
        var dispatcher=scope.ServiceProvider.GetRequiredService<EmailOutboxDispatcher>();
        var queued=await db.EmailOutboxMessages.CountAsync(x=>x.DeliveredAtUtc==null&&x.FailedAtUtc==null);
        Check(queued==2,"Payment and reschedule confirmations are both queued, without false sent claims");
        Check(await dispatcher.DispatchAsync()==0,"Real SMTP authentication failure does not undo financial commit");
        Check(await db.EmailOutboxMessages.AnyAsync(x=>x.Attempts==1&&x.DeliveredAtUtc==null&&x.LastFailureType==nameof(EmailDeliveryException)),"SMTP failure is retained with sanitized bounded retry state");
        smtp.RejectAuthentication=false;
        await db.EmailOutboxMessages.ExecuteUpdateAsync(s=>s.SetProperty(x=>x.NextAttemptAtUtc,DateTime.UtcNow.AddMinutes(-1)));
        Check(await dispatcher.DispatchAsync()==queued && smtp.Messages.Count==priorMessages+queued,"Committed outbox retries through real loopback SMTP");
        Check(await dispatcher.DispatchAsync()==0 && smtp.Messages.Count==priorMessages+queued,"Delivered item is not sent again on ordinary retries");
    }

    static async Task AuthenticationRecovery(string connection,SmtpFixture smtp,Uri mapUrl,string root,Dictionary<string,string> passwords)
    {
        await using var factory=new ReleaseFactory(connection,smtp.Port,mapUrl,root);
        using(var galleryClient=factory.CreateClient(new(){AllowAutoRedirect=false})) {
            using var response=await galleryClient.GetAsync("/Home/Gallery");
            var gallery=await response.Content.ReadAsStringAsync();
            Check(response.StatusCode==HttpStatusCode.OK&&gallery.Contains("Moments that make"),"Anonymous HTTP Gallery serves the actual compiled editorial view");
            Check(Regex.Matches(gallery,"data-portfolio-src=").Count==7&&Regex.Matches(gallery,"data-portfolio-src=\"/images/client/").Count==7,"Gallery includes only seven curated public project photographs");
            Check(gallery.Contains("/Bookings/CreateStepOne")&&gallery.Contains("aria-current=\"page\" href=\"/Home/Gallery\""),"Gallery preserves booking route and current footer navigation");
            Check(gallery.Contains("Monarch / Rio Jones Photography")&&!gallery.Contains("/App_Data/")&&!gallery.Contains("/uploads/")&&!gallery.Contains("/FeedbackMedia/"),"Gallery preserves credit and does not expose private or uploaded media paths");
        }
        using var client=await Login(factory,"Client",passwords["Client"]);
        using var scope=factory.Services.CreateScope();
        var users=scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<ApplicationUser>>();
        var user=(await users.FindByEmailAsync("client@example.test"))!;
        var recovery=scope.ServiceProvider.GetRequiredService<AccountCredentialRecovery>();
        Check(!(await recovery.InvalidateAsync(user,false)).Succeeded,"Credential invalidation refuses an unverified recovery channel");
        Check((await recovery.InvalidateAsync(user,true)).Succeeded && !await users.CheckPasswordAsync(user,passwords["Client"]),"Authorized credential invalidation rejects old password and preserves recovery");
        using(var anonymous=factory.CreateClient(new(){AllowAutoRedirect=false,HandleCookies=true})) {
            var token=await GetToken(anonymous,"/Account/ForgotPassword");
            using(var response=await Post(anonymous,"/Account/ForgotPassword",token,("Email","client@example.test"))) Check(response.StatusCode==HttpStatusCode.Redirect,"Actual password recovery sends through loopback SMTP");
            var message=smtp.Messages.Last();
            var link=WebUtility.HtmlDecode(Regex.Match(message.HtmlBody ?? "","href='([^']+)'",RegexOptions.IgnoreCase).Groups[1].Value);
            var query=Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(link).Query);
            var resetToken=await GetToken(anonymous,new Uri(link).PathAndQuery);
            var replacement=Password();
            using(var response=await Post(anonymous,"/Account/ResetPassword",resetToken,("Email","client@example.test"),("Token",query["token"].ToString()),("NewPassword",replacement),("ConfirmPassword",replacement))) Check(response.StatusCode==HttpStatusCode.Redirect,"Real recovery token resets password through HTTP");
            passwords["Client"]=replacement;
        }
        using var fresh=await Login(factory,"Client",passwords["Client"]);
        // Force normal Identity security-stamp revalidation without a one-minute wait.
        factory.Services.GetRequiredService<IOptions<Microsoft.AspNetCore.Identity.SecurityStampValidatorOptions>>().Value.ValidationInterval=TimeSpan.Zero;
        using(var response=await client.GetAsync("/Bookings/MyBookings")) Check(response.StatusCode==HttpStatusCode.Redirect&&response.Headers.Location!.ToString().Contains("Login"),"Previously issued real cookie is rejected after credential invalidation");
        var staff=(await users.FindByEmailAsync("staff@example.test"))!;
        for(var i=0;i<5;i++) {
            using var bad=factory.CreateClient(new(){AllowAutoRedirect=false,HandleCookies=true});
            var token=await GetToken(bad,"/Account/Login");
            using var response=await Post(bad,"/Account/Login",token,("Email","staff@example.test"),("Password",Password()));
            Check(response.StatusCode==HttpStatusCode.OK,"Incorrect real password attempt rejected");
        }
        await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Entry(staff).ReloadAsync();
        var actual=await users.FindByIdAsync(staff.Id);
        Check(actual!=null && await users.IsLockedOutAsync(actual),"Five failed HTTP logins trigger Identity lockout");
    }

    static async Task ConcurrentReschedules(ApplicationDbContext db,HttpClient staff,string token,Booking original,int serviceId)
    {
        var target=DateTime.Today.AddDays(100);
        Booking Make(DateTime day,int hour) => new(){ClientId=original.ClientId,ApplicationUserId=original.ApplicationUserId,ServiceId=serviceId,
            EventDate=day,StartTime=day.AddHours(hour),EndTime=day.AddHours(hour+1),Status=BookingStatus.Confirmed,FinalPrice=10000,VenueLatitude=14.58125,VenueLongitude=121.1258};
        var first=Make(target,8);var second=Make(target,10);var third=Make(target.AddDays(1),8);var fourth=Make(target.AddDays(2),8);
        db.Bookings.AddRange(first,second,third,fourth);await db.SaveChangesAsync();
        db.Payments.AddRange(new Payment{BookingId=third.Id,Amount=2000,Status=PaymentStatus.Verified,ProofImagePath="synthetic-reschedule-third"},new Payment{BookingId=fourth.Id,Amount=2000,Status=PaymentStatus.Verified,ProofImagePath="synthetic-reschedule-fourth"});await db.SaveChangesAsync();
        RescheduleRequest Move(Booking b,int hour)=>new(){BookingId=b.Id,OriginalDate=b.EventDate,OriginalStartTime=b.StartTime,OriginalEndTime=b.EndTime,
            RequestedDate=target,RequestedStartTime=target.AddHours(hour),RequestedEndTime=target.AddHours(hour+1),Reason="Concurrent release fixture",Status=RescheduleRequestStatus.Pending};
        var a=Move(third,12);var b=Move(fourth,14);db.RescheduleRequests.AddRange(a,b);await db.SaveChangesAsync();
        var responses=await Task.WhenAll(Post(staff,$"/RescheduleRequests/Approve/{a.Id}",token),Post(staff,$"/RescheduleRequests/Approve/{b.Id}",token));
        foreach(var response in responses){Check(response.StatusCode==HttpStatusCode.Redirect||response.StatusCode==HttpStatusCode.Conflict,"Concurrent reschedule responds with a safe redirect or conflict");response.Dispose();}
        Check(await db.Bookings.AsNoTracking().CountAsync(x=>x.EventDate==target&&x.Status==BookingStatus.Confirmed)==3,"Concurrent real-cookie rescheduling preserves three confirmed bookings per day");
        Check(await db.RescheduleRequests.AsNoTracking().CountAsync(x=>(x.Id==a.Id||x.Id==b.Id)&&x.Status==RescheduleRequestStatus.Approved)==1,"Only one concurrent reschedule consumes the last daily slot");
    }

    static async Task IntegrityChecks(ApplicationDbContext db,int bookingId,int paymentId)
    {
        var invalidAmountRejected=false;
        try { await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE Payments SET Amount=-1 WHERE Id={paymentId}"); }
        catch(SqlException error) when(error.Number==547){invalidAmountRejected=true;}
        Check(invalidAmountRejected,"SQL check constraint rejects negative financial amounts independently of controllers");
        var historyProtected=false;
        try {await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM Bookings WHERE Id={bookingId}");}
        catch(SqlException error) when(error.Number==547){historyProtected=true;}
        Check(historyProtected&&await db.Payments.AnyAsync(x=>x.Id==paymentId),"SQL foreign keys prevent cascading removal of financial history");
        var uniqueEvent=false;
        var eventKey="payment-verified:"+paymentId;
        try {await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO EmailOutboxMessages (EventKey,Recipient,Subject,HtmlBody,CreatedAtUtc,NextAttemptAtUtc,Attempts) VALUES ({eventKey},'sink@example.test','duplicate','fixture',SYSUTCDATETIME(),SYSUTCDATETIME(),0)");}
        catch(SqlException error) when(error.Number is 2601 or 2627){uniqueEvent=true;}
        Check(uniqueEvent,"SQL unique index rejects duplicate outbox event identity");
    }

    static async Task ConcurrentRefunds(ApplicationDbContext db,HttpClient owner,string token,int bookingId)
    {
        var payment=new Payment{BookingId=bookingId,Amount=2000,Status=PaymentStatus.Verified};db.Payments.Add(payment);await db.SaveChangesAsync();
        RefundRequest Make()=>new(){BookingId=bookingId,OriginalPaymentId=payment.Id,Amount=1500,Status=RefundStatus.UnderReview};
        var a=Make();var b=Make();db.RefundRequests.AddRange(a,b);await db.SaveChangesAsync();
        var responses=await Task.WhenAll(Post(owner,$"/Payments/ApproveRefund/{a.Id}",token),Post(owner,$"/Payments/ApproveRefund/{b.Id}",token));
        foreach(var response in responses){Check(response.StatusCode==HttpStatusCode.Redirect||response.StatusCode==HttpStatusCode.Conflict,"Concurrent refund review returns a safe redirect or conflict");response.Dispose();}
        var approved=await db.RefundRequests.AsNoTracking().Where(x=>x.OriginalPaymentId==payment.Id&&x.Status==RefundStatus.Approved).ToListAsync();
        Check(approved.Count==1&&approved.Sum(x=>x.ApprovedAmount??x.Amount)==1500,"Concurrent refund approvals cannot reserve more than the verified original receipt");
    }

    static async Task FinancialRollback(ApplicationDbContext db,string connection,int smtpPort,Uri mapUrl,string root,string password,Booking original,int serviceId)
    {
        var date=DateTime.Today.AddDays(160);
        var booking=new Booking{ClientId=original.ClientId,ApplicationUserId=original.ApplicationUserId,ServiceId=serviceId,EventDate=date,StartTime=date.AddHours(9),EndTime=date.AddHours(10),FinalPrice=10000,Status=BookingStatus.AwaitingVerification,VenueLatitude=14.58125,VenueLongitude=121.1258,VenueVerificationStatus=VenueLocationPolicy.CustomerConfirmed,TravelFeeStatus=VenueLocationPolicy.Calculated};
        var payment=new Payment{Booking=booking,Amount=2000,Status=PaymentStatus.Pending};db.Payments.Add(payment);await db.SaveChangesAsync();
        await using var factory=new ReleaseFactory(connection,smtpPort,mapUrl,root,failVerificationAudit:true);
        using var owner=await Login(factory,"Owner",password);var token=await GetToken(owner,"/Dashboard/Owner");
        owner.DefaultRequestHeaders.Add("X-Owner-Action","true");
        using(var response=await Post(owner,$"/Payments/Verify/{payment.Id}",token)) Check(response.StatusCode==HttpStatusCode.InternalServerError && !(await response.Content.ReadAsStringAsync()).Contains("Synthetic audit outage"),"Audit outage returns a generic financial error without internal details");
        Check(await db.Payments.AsNoTracking().AnyAsync(x=>x.Id==payment.Id&&x.Status==PaymentStatus.Pending)
            && await db.Bookings.AsNoTracking().AnyAsync(x=>x.Id==booking.Id&&x.Status==BookingStatus.AwaitingVerification),"Audit failure rolls back payment and booking status atomically");
        Check(!await db.EmailOutboxMessages.AnyAsync(x=>x.EventKey=="payment-verified:"+payment.Id)
            && !await db.BookingTimelines.AnyAsync(x=>x.BookingId==booking.Id&&x.EventType==TimelineEventType.PaymentVerified),"Failed financial transaction leaves no confirmation email or success timeline");
    }

    static async Task RestoreTests(ApplicationDbContext db,string connection,string database,string root,int smtpPort,Uri mapUrl,string clientPassword,bool retainedFullSql)
    {
        var restored=database+"_restored";
        var master=new SqlConnectionStringBuilder(connection){InitialCatalog="master"}.ConnectionString;
        await using var sql=new SqlConnection(master);await sql.OpenAsync();
        // LocalDB runs as the operator; the explicitly opted-in local Windows SQL service does not.
        // Use that instance's existing SQL-owned directories, never change ACLs or service identity.
        var backupRoot=root;var dataRoot=root;var logRoot=root;
        if(retainedFullSql || Environment.GetEnvironmentVariable("ARIES_TEST_USE_DEFAULT_SQL")=="true") {
            using var paths=new SqlCommand("SELECT CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultBackupPath')), CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultDataPath')), CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultLogPath'))",sql);
            using var reader=await paths.ExecuteReaderAsync();await reader.ReadAsync();
            backupRoot=reader.GetString(0);dataRoot=reader.GetString(1);logRoot=reader.GetString(2);
            if(!Path.IsPathFullyQualified(backupRoot)||!Path.IsPathFullyQualified(dataRoot)||!Path.IsPathFullyQualified(logRoot))throw new Exception("SQL-owned local staging paths unavailable.");
        }
        var backup=Path.Combine(backupRoot,database+"_synthetic.bak");
        async Task Execute(string text,params (string,object)[] values) {using var cmd=new SqlCommand(text,sql){CommandTimeout=120};foreach(var pair in values)cmd.Parameters.AddWithValue(pair.Item1,pair.Item2);await cmd.ExecuteNonQueryAsync();}
        if (retainedFullSql) {
            // Ask the SQL service account, which may see files inaccessible to the operator.
            using var exists = new SqlCommand("EXEC master.dbo.xp_fileexist @path",sql);
            exists.Parameters.AddWithValue("@path",backup);
            using var reader = await exists.ExecuteReaderAsync();
            if (!await reader.ReadAsync() || reader.IsDBNull(0) || Convert.ToInt32(reader.GetValue(0)) != 0
                || reader.IsDBNull(1) || Convert.ToInt32(reader.GetValue(1)) != 0)
                throw new Exception("Synthetic backup target cannot be verified as unused.");
            Console.WriteLine($"SYNTHETIC BACKUP TARGET: {backup}; it will be retained.");
        }
        await Execute($"BACKUP DATABASE [{database}] TO DISK=@path WITH COPY_ONLY, CHECKSUM",("@path",backup));
        await Execute("RESTORE VERIFYONLY FROM DISK=@path WITH CHECKSUM",("@path",backup));
        var watch=Stopwatch.StartNew();
        try {
            string? data=null,log=null;
            using(var cmd=new SqlCommand("RESTORE FILELISTONLY FROM DISK=@path",sql)) {cmd.Parameters.AddWithValue("@path",backup);using var reader=await cmd.ExecuteReaderAsync();while(await reader.ReadAsync()){if(reader["Type"].ToString()=="D")data=reader["LogicalName"].ToString();else if(reader["Type"].ToString()=="L")log=reader["LogicalName"].ToString();}}
            if(data==null||log==null)throw new Exception("Backup logical files missing.");
            await Execute($"IF DB_ID('{restored}') IS NOT NULL THROW 50000, 'Restore target already exists', 1; RESTORE DATABASE [{restored}] FROM DISK=@path WITH MOVE @data TO @mdf, MOVE @log TO @ldf, RECOVERY, CHECKSUM",
                ("@path",backup),("@data",data),("@log",log),("@mdf",Path.Combine(dataRoot,restored+".mdf")),("@ldf",Path.Combine(logRoot,restored+"_log.ldf")));
            await Execute($"DBCC CHECKDB ([{restored}]) WITH NO_INFOMSGS");
            var restoredConnection=new SqlConnectionStringBuilder(connection){InitialCatalog=restored}.ConnectionString;
            await using(var integrityConnection=new SqlConnection(restoredConnection)) {
                await integrityConnection.OpenAsync();
                using var command=new SqlCommand("DBCC CHECKCONSTRAINTS WITH ALL_CONSTRAINTS",integrityConnection);
                using var reader=await command.ExecuteReaderAsync();
                Check(!reader.HasRows,"Restored SQL database passes relational/check-constraint validation");
            }
            await using var restoredDb=new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>().UseSqlServer(restoredConnection).Options);
            Check(await restoredDb.Bookings.CountAsync()==await db.Bookings.CountAsync()&&await restoredDb.Payments.SumAsync(x=>x.Amount)==await db.Payments.SumAsync(x=>x.Amount),"Native SQL backup restores booking count and financial totals into a different database");
            Check(await restoredDb.RefundRequests.CountAsync()==await db.RefundRequests.CountAsync()
                && await restoredDb.BookingTimelines.CountAsync()==await db.BookingTimelines.CountAsync()
                && (await restoredDb.Database.GetAppliedMigrationsAsync()).SequenceEqual(await db.Database.GetAppliedMigrationsAsync()),"Restored refund, timeline and migration history match the source snapshot");
            await using(var factory=new ReleaseFactory(restoredConnection,smtpPort,mapUrl,root)) {using var client=await Login(factory,"Client",clientPassword);Check((await client.GetAsync("/Bookings/MyBookings")).StatusCode==HttpStatusCode.OK,"Actual application authenticates and reads restored SQL database");}
            // The uniquely named restored synthetic copy is the only downgrade target.
            // Remove the new fields to construct the pre-policy schema, then test its forward upgrade.
            var baseline = restoredDb.Database.GetMigrations().TakeWhile(m=>m!="20261102185718_AddBookingPaymentFeedbackPolicy").Last();
            var migrator = restoredDb.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>();
            await migrator.MigrateAsync(baseline);
            await migrator.MigrateAsync();
            Check(await restoredDb.Bookings.CountAsync()==await db.Bookings.CountAsync()
                && await restoredDb.Payments.SumAsync(p=>p.Amount)==await db.Payments.SumAsync(p=>p.Amount)
                && await restoredDb.RefundRequests.CountAsync()==await db.RefundRequests.CountAsync()
                && await restoredDb.EventFeedbacks.CountAsync()==await db.EventFeedbacks.CountAsync(),
                "Forward upgrade from populated pre-policy schema preserves bookings, money, refunds and feedback");
            Check(!await restoredDb.Payments.AnyAsync(p=>p.InitialVerificationAtUtc!=null)
                && !await restoredDb.EventFeedbacks.AnyAsync(f=>f.SharingPreference!=null),
                "Legacy verification timestamps and consent are not fabricated by either migration");
            await using(var upgradedFactory=new ReleaseFactory(restoredConnection,smtpPort,mapUrl,root)) {
                using var upgradedClient=await Login(upgradedFactory,"Client",clientPassword);
                Check((await upgradedClient.GetAsync("/Bookings/MyBookings")).StatusCode==HttpStatusCode.OK,
                    "Application starts and reads legacy records after the two forward migrations");
            }
            watch.Stop();restoreSeconds=watch.Elapsed.TotalSeconds;Console.WriteLine($"RESTORE EVIDENCE: synthetic source only; CHECKSUM/VERIFYONLY/CHECKDB passed; recovery {restoreSeconds:F2} seconds.");
            if (!retainedFullSql) await restoredDb.Database.EnsureDeletedAsync();
        }
        finally {
            if (retainedFullSql) Console.WriteLine($"RESTORE TARGET RETAINED IF CREATED: {restored} on .\\MSSQLSERVER01; synthetic backup: {backup}.");
            else {
                if(!Regex.IsMatch(restored,"^AriesReleaseIntegration_[0-9a-f]{32}_restored$"))throw new Exception("Unsafe restore cleanup target.");
                await Execute($"IF DB_ID('{restored}') IS NOT NULL BEGIN ALTER DATABASE [{restored}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{restored}]; END");
                // Delete only this generated synthetic backup; no recursive cleanup or permission edits.
                try {File.Delete(backup);}catch(UnauthorizedAccessException){Console.WriteLine("Synthetic SQL backup retained in protected SQL-owned backup directory; operator cleanup may be required.");}
            }

        }
    }
}
