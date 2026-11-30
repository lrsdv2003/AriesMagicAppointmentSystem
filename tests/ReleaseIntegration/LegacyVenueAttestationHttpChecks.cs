using System.Net;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using Microsoft.EntityFrameworkCore;

/// <summary>Real-cookie tests against a retained, isolated synthetic SQL database only.</summary>
internal static class LegacyVenueAttestationHttpChecks
{
    public static async Task RunAsync(HttpClient staff, HttpClient client, ApplicationDbContext db,
        string staffToken, string clientToken, Action<bool,string> check)
    {
        var source=await db.Bookings.AsNoTracking().FirstAsync(b=>b.ApplicationUserId!=null);
        var start=DateTime.Today.AddDays(640).AddHours(10);
        var legacy=new Booking {
            ClientId=source.ClientId,ApplicationUserId=source.ApplicationUserId,ServiceId=source.ServiceId,
            PackageName=source.PackageName,EventType="Company Events",PartyVenue="Legacy synthetic venue",
            EventDate=start.Date,StartTime=start,EndTime=start.AddHours(1),Status=BookingStatus.AwaitingVerification,
            BasePrice=13000m,TravelFee=777m,FinalPrice=13777m,IsServiceable=true,
            ContactPerson="Synthetic client",ContactNumber="09123456789",PaxCount=20
        };
        var payment=new Payment { Booking=legacy,Amount=2000m,Status=PaymentStatus.Pending,
            PaymentMethod="GCash",ProofImagePath="synthetic-legacy-proof.png" };
        db.Payments.Add(payment); await db.SaveChangesAsync();

        (string,string)[] Fields(string lat="14.90000",string lon="121.1258",bool confirm=true) =>
        [ ("latitude",lat), ("longitude",lon), ("correctedAddress","Legacy synthetic venue, Quezon City"),
          ("reviewReason","Confirmed event pin with the client by telephone."),
          ("confirmClientLocation",confirm?"true":"false") ];
        async Task<HttpResponseMessage> Post(HttpClient user,string? token,(string,string)[] fields)
        {
            var items=fields.Select(x=>new KeyValuePair<string,string>(x.Item1,x.Item2)).ToList();
            if(token!=null)items.Add(new("__RequestVerificationToken",token));
            return await user.PostAsync($"/Bookings/ResolveVenue/{legacy.Id}",new FormUrlEncodedContent(items));
        }
        async Task<bool> StillUnreviewed()=>await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==legacy.Id
            && b.VenueVerificationStatus==null && b.TravelFeeStatus==null && b.TravelFee==777m && b.FinalPrice==13777m);

        using(var page=await staff.GetAsync($"/Bookings/Details/{legacy.Id}"))
            check(page.StatusCode==HttpStatusCode.OK && (await page.Content.ReadAsStringAsync()).Contains("Confirm legacy booking location"),
                "Staff can find the legacy venue confirmation on the booking details");
        using(var forbidden=await Post(client,clientToken,Fields()))
            check(forbidden.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Redirect && await StillUnreviewed(),
                "Client cannot attest a legacy booking venue using the Staff endpoint");
        using(var noToken=await Post(staff,null,Fields()))
            check(noToken.StatusCode==HttpStatusCode.BadRequest && await StillUnreviewed(),
                "Legacy venue attestation requires anti-forgery validation");
        using(var noConsent=await Post(staff,staffToken,Fields(confirm:false)))
            check(await StillUnreviewed(),"Legacy venue cannot be attested without an explicit client-confirmation statement");
        using(var invalid=await Post(staff,staffToken,Fields("7.58125","125.1258")))
            check(await StillUnreviewed(),"Out-of-service legacy location cannot be attested");

        var peer=new Booking { ClientId=source.ClientId,ApplicationUserId=source.ApplicationUserId,
            ServiceId=source.ServiceId,PackageName=source.PackageName,EventType="Company Events",PartyVenue="Synthetic preceding event",
            EventDate=start.Date,StartTime=start.AddHours(-2),EndTime=start.AddHours(-1),Status=BookingStatus.Confirmed,
            VenueLatitude=14.58125,VenueLongitude=121.1258,BasePrice=10000m,FinalPrice=10000m,IsServiceable=true,
            ContactPerson="Synthetic client",ContactNumber="09123456789",PaxCount=20 };
        db.Bookings.Add(peer);await db.SaveChangesAsync();
        using(var conflict=await Post(staff,staffToken,Fields()))
            check(await StillUnreviewed(),"Legacy attestation cannot create an infeasible neighboring travel route");
        peer.Status=BookingStatus.Cancelled;await db.SaveChangesAsync();

        using(var accepted=await Post(staff,staffToken,Fields()))
            check(accepted.StatusCode==HttpStatusCode.Redirect,"Authorized Staff confirms a serviceable legacy venue");
        var persisted=await db.Bookings.AsNoTracking().SingleAsync(b=>b.Id==legacy.Id);
        check(persisted.VenueVerificationStatus==VenueLocationPolicy.StaffVerified
            && persisted.VenueLatitude==14.9 && persisted.VenueLongitude==121.1258
            && persisted.PartyVenue=="Legacy synthetic venue, Quezon City" && persisted.VenueStaffReviewedAtUtc.HasValue,
            "Attestation stores the client-confirmed location with reviewer status");
        check(persisted.Status==BookingStatus.AwaitingVerification && persisted.TravelFeeStatus==null
            && persisted.BasePrice==13000m && persisted.TravelFee==777m && persisted.FinalPrice==13777m
            && await db.Payments.AsNoTracking().AnyAsync(p=>p.Id==payment.Id && p.Status==PaymentStatus.Pending && p.Amount==2000m),
            "Legacy attestation preserves original status, amounts, and pending payment");
        check(await db.BookingTimelines.AnyAsync(t=>t.BookingId==legacy.Id && t.EventType=="LegacyVenueReviewed")
            && await db.SystemActivities.AnyAsync(a=>a.Type==SystemActivityType.BookingVenueReviewed && a.AffectedRecordId==legacy.Id.ToString()),
            "Legacy venue attestation records an audit and timeline entry");
        using(var repeat=await Post(staff,staffToken,Fields("14.58125","121.1258")))
            check(await db.Bookings.AsNoTracking().AnyAsync(b=>b.Id==legacy.Id && b.VenueLatitude==14.9 && b.TravelFee==777m),
                "Repeated legacy attestation cannot change the confirmed venue or financial terms");
    }
}
