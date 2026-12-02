using System.Net;
using System.Text.RegularExpressions;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using Microsoft.EntityFrameworkCore;

internal static class OwnerArchivesHttpChecks
{
    private static async Task<(HttpStatusCode Status,string Html)> Read(HttpClient client,string url)
    {
        using var response=await client.GetAsync(url);
        return (response.StatusCode,await response.Content.ReadAsStringAsync());
    }
    private static string Table(string html)
    {
        var start=html.IndexOf("<table class=\"table owner-audit-table staff-data-table align-middle owner-history-table\"",StringComparison.Ordinal);
        var end=start<0?-1:html.IndexOf("</table>",start,StringComparison.Ordinal);
        if(start<0||end<0)throw new InvalidOperationException("Owner unified History table not rendered");
        return html[start..(end+8)];
    }
    private static int Rows(string html)
    {
        var match=Regex.Match(html,@"<tbody\b[^>]*>(.*?)</tbody>",RegexOptions.Singleline);
        return Regex.Matches(match.Groups[1].Value,@"<tr\b(?![^>]*staff-data-table-empty-row)").Count;
    }
    public static async Task RunAsync(HttpClient owner,HttpClient staff,HttpClient client,
        ApplicationDbContext db,Action<bool,string> check)
    {
        var testClientName="OwnerArchivesHttp"+Guid.NewGuid().ToString("N");
        var person=new User{FullName=testClientName,Email=testClientName+"@example.test",Role="Client"};
        var historicalPackage=new Service{Name="Archive preserved package "+testClientName,
            Price=10000,DurationInHours=2,IsArchived=true};
        var baseUtc=DateTime.UtcNow.Date.AddDays(-170);
        var bookings=Enumerable.Range(0,8).Select(i=>{
            var when=baseUtc.AddDays(i+15);
            return new Booking{
                Client=person,Service=historicalPackage,PackageName=historicalPackage.Name,
                Status=BookingStatus.Terminal[i % BookingStatus.Terminal.Count],
                EventDate=when,StartTime=when.AddHours(10),EndTime=when.AddHours(12),
                CreatedAt=baseUtc.AddDays(i),ArchivedAt=i==0?null:baseUtc.AddDays(i+27),
                TrashReason=TrashReason.BookingRequestExpired,
                EventType="Birthday",PartyVenue="Isolated archived venue",FinalPrice=10000
            };
        }).ToList();
        var active = new[] { BookingStatus.Pending, BookingStatus.AwaitingDownpayment,
            BookingStatus.AwaitingVerification, BookingStatus.Confirmed }.Select(status => new Booking {
                Client=person, Service=historicalPackage, PackageName=historicalPackage.Name,
                Status=status, EventDate=baseUtc, StartTime=baseUtc.AddHours(10), EndTime=baseUtc.AddHours(12),
                EventType="Birthday", PartyVenue="Isolated active venue", FinalPrice=10000
            }).ToList();
        db.Bookings.AddRange(bookings.Concat(active));
        await db.SaveChangesAsync();
        try
        {
            var url="/History/Index?Search="+Uri.EscapeDataString(testClientName);
            string Code(Booking booking) => $"BK-{booking.CreatedAt.Year}-{booking.Id:D3}";
            var first=await Read(owner,url);
            var firstTable=Table(first.Html);
            check(first.Status==HttpStatusCode.OK && Rows(firstTable)==5 &&
                  first.Html.Contains("8 matching records") && first.Html.Contains("Page 1 of 2"),
                  "Owner History renders five terminal rows and an accurate total before pagination");
            check(Regex.Matches(firstTable,@"<th scope=""col""").Count==6 &&
                  firstTable.Contains("Payment status") && !first.Html.Contains("href=\"/TrashHistory"),
                  "Owner History uses the shared table with payment status and one navigation entry");
            var second=await Read(owner,url+"&Page=2");
            var secondTable=Table(second.Html);
            check(second.Status==HttpStatusCode.OK && Rows(secondTable)==3 &&
                  bookings.All(b=>firstTable.Contains(Code(b)) != secondTable.Contains(Code(b))) &&
                  active.All(b=>!firstTable.Contains(Code(b)) && !secondTable.Contains(Code(b))),
                  "Both pages contain every terminal booking exactly once and exclude all active states");
            var oldest=Table((await Read(owner,url+"&SortBy=Oldest")).Html);
            check(oldest.IndexOf(Code(bookings[0]),StringComparison.Ordinal) <
                  oldest.IndexOf(Code(bookings[4]),StringComparison.Ordinal),
                  "Oldest sort is applied before limiting the page");
            var invalidPage=await Read(owner,url+"&Page=9999");
            check(Rows(Table(invalidPage.Html))==3 && invalidPage.Html.Contains("Page 2 of 2"),
                  "Unified History clamps an out-of-range page after applying search");
            check(Table((await Read(owner,url+"-no-match")).Html).Contains("No matching records found."),
                  "Filtered empty History offers a distinct empty state");
            check(Rows(Table((await Read(owner,url+"&BookingStatus=Pending")).Html))==0,
                  "Forged active status cannot escape the terminal restriction");
            foreach(var status in BookingStatus.Terminal)
            {
                var filtered=Table((await Read(owner,url+"&BookingStatus="+status)).Html);
                check(Rows(filtered)==2 && bookings.Where(b=>b.Status==status).All(b=>filtered.Contains(Code(b))),
                      status+" status filter returns its exact records");
            }
            foreach(var item in bookings.Take(4))
            {
                var ownerDetails=await Read(owner,"/History/Details/"+item.Id);
                var staffDetails=await Read(staff,"/History/Details/"+item.Id);
                check(ownerDetails.Status==HttpStatusCode.OK && staffDetails.Status==HttpStatusCode.OK &&
                      ownerDetails.Html.Contains(Code(item)) && staffDetails.Html.Contains(Code(item)) &&
                      ownerDetails.Html.Contains("Payment Summary") && !staffDetails.Html.Contains("Verified payments"),
                      item.Status+" details allow both internal roles with Owner-only finance");
            }
            var unstamped=await Read(owner,"/History/Details/"+bookings[0].Id);
            check(unstamped.Html.Contains("Not recorded"),"Missing historical metadata is displayed accurately");
            foreach(var item in active)
                check((await Read(owner,"/History/Details/"+item.Id)).Status==HttpStatusCode.NotFound,
                      item.Status+" cannot be opened through historical details");
            using(var legacy=await owner.GetAsync("/TrashHistory/Index?Search="+Uri.EscapeDataString(testClientName)))
                check(legacy.StatusCode==HttpStatusCode.Redirect && legacy.Headers.Location?.OriginalString.Contains("/History?Search=")==true,
                      "Legacy Owner Archives index redirects to History and preserves search");
            using(var legacy=await owner.GetAsync("/TrashHistory/Details/"+bookings[6].Id))
                check(legacy.StatusCode==HttpStatusCode.Redirect &&
                      legacy.Headers.Location?.OriginalString=="/History/Details/"+bookings[6].Id,
                      "Legacy Owner Archives detail redirects to the canonical booking ID");
            foreach(var (http,role) in new[]{(staff,"Staff"),(client,"Client")})
                check((await Read(http,"/TrashHistory/Index")).Status!=HttpStatusCode.OK &&
                      (await Read(http,"/TrashHistory/Details/"+bookings[6].Id)).Status!=HttpStatusCode.OK,
                      role+" cannot use the Owner-only legacy entry points");
            check((await Read(client,url)).Status!=HttpStatusCode.OK,"Client cannot open internal History");
            var persisted=await db.Bookings.AsNoTracking().Where(b=>b.ClientId==person.Id).ToListAsync();
            var archivedPackage=await db.Services.AsNoTracking().AnyAsync(s=>s.Id==historicalPackage.Id&&s.IsArchived);
            var ids=bookings.Select(b=>b.Id).ToList();
            check(persisted.Count==12 && persisted.All(b=>b.ServiceId==historicalPackage.Id) &&
                  bookings.Concat(active).All(b=>persisted.Any(p=>p.Id==b.Id && p.Status==b.Status && p.ArchivedAt==b.ArchivedAt)) &&
                  !await db.BookingTimelines.AnyAsync(t=>ids.Contains(t.BookingId)) && archivedPackage,
                  "History reads preserve status, archive metadata and package links without writing lifecycle events");
        }
        finally
        {
            db.Bookings.RemoveRange(bookings.Concat(active));
            db.Services.Remove(historicalPackage);
            db.LegacyUsers.Remove(person);
            await db.SaveChangesAsync();
        }
    }
}
