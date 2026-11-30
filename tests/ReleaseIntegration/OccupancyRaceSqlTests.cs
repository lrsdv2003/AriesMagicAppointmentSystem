using System.Net;
using AriesMagicAppointmentSystem.Data;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// Exercises the real HTTP decision actions and the background history service against SQL.
internal static class OccupancyRaceSqlTests
{
    public static async Task RunAsync(ApplicationDbContext db, ReleaseFactory factory,
        HttpClient client, HttpClient owner, HttpClient secondOwner,
        string clientToken, string ownerToken, string secondOwnerToken,
        Service package, User legacy, string clientId, string otherId, string proofPath,
        Func<HttpClient, string, string, (string, string)[], Task<HttpResponseMessage>> post,
        Action<bool, string> check)
    {
        Booking Make(int days, string status, string actor, int hour) => new()
        {
            ClientId=legacy.Id, ApplicationUserId=actor, ServiceId=package.Id,
            PackageName=package.Name, BasePrice=package.Price, FinalPrice=package.Price,
            RequiredDownpayment=2000, EventDate=DateTime.Today.AddDays(days),
            StartTime=DateTime.Today.AddDays(days).AddHours(hour),
            EndTime=DateTime.Today.AddDays(days).AddHours(hour+3), Status=status,
            PartyVenue="Synthetic findings venue, Philippines", VenueLatitude=14.58125,
            VenueLongitude=121.1258, ContactPerson="Synthetic client", ContactNumber="09123456789",
            EventType="Company Events", Motif="Navy", PaxCount=20, IsServiceable=true
        };
        var expanded = new Service { Name="Synthetic longer race package", Price=22000, DurationInHours=6 };
        var existing=Make(210,BookingStatus.Confirmed,clientId,9);
        db.Services.Add(expanded);
        db.Payments.Add(new Payment { Booking=existing, Amount=2000, Status=PaymentStatus.Verified, ProofImagePath=proofPath });
        await db.SaveChangesAsync();
        using(var proposed=await post(owner,"/BookingChanges/Propose",ownerToken,
            new[]{("BookingId",existing.Id.ToString()),("ServiceId",expanded.Id.ToString()),("Venue",existing.PartyVenue)}))
            check(proposed.StatusCode==HttpStatusCode.Redirect,"Confirmed change race proposal receives a controlled response");
        var proposal=await ConfirmedBookingChangePolicy.PendingAsync(db,existing.Id);
        check(proposal!=null && proposal.NewEndTime==existing.StartTime.AddHours(6),
            "Confirmed change race has an actual pending duration increase");

        // The later event is legal with the original duration and conflicts with the revision.
        // A pending proof already reserves that slot, so acceptance must recheck it under the lock.
        var candidate=Make(210,BookingStatus.AwaitingVerification,otherId,13);
        var payment=new Payment { Booking=candidate, Amount=2000, Status=PaymentStatus.Pending, ProofImagePath=proofPath };
        db.Payments.Add(payment); await db.SaveChangesAsync();
        var decisionGate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<HttpResponseMessage> Accept() { await decisionGate.Task; return await post(client,"/BookingChanges/Accept",clientToken,
            new[]{("id",existing.Id.ToString()),("token",proposal!.Token.ToString("D")),("acceptChange","true")}); }
        async Task<HttpResponseMessage> Verify() { await decisionGate.Task; return await post(secondOwner,"/Payments/Verify/"+payment.Id,secondOwnerToken,Array.Empty<(string,string)>()); }
        var acceptTask=Accept(); var verifyTask=Verify(); decisionGate.SetResult();
        await Task.WhenAll(acceptTask,verifyTask).WaitAsync(TimeSpan.FromSeconds(45));
        using var accepted=await acceptTask; using var verified=await verifyTask;
        check((accepted.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Conflict) &&
              (verified.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Conflict),
            "Confirmed change and competing confirmation return controlled responses");
        var after=await db.Bookings.AsNoTracking().Where(b=>b.Id==existing.Id||b.Id==candidate.Id).ToListAsync();
        check(after.Count==2 && !BookingSchedulePolicy.OverlapsWithBuffer(after.Single(b=>b.Id==existing.Id).StartTime,
                after.Single(b=>b.Id==existing.Id).EndTime,after.Single(b=>b.Id==candidate.Id).StartTime,
                after.Single(b=>b.Id==candidate.Id).EndTime),
            "A pending later proof prevents an incompatible confirmed-booking change");

        // Synthetic past-dated bookings reproduce a verification concurrent with the
        // automatic completion boundary. The service and MVC request use separate scopes.
        var due=Make(-30,BookingStatus.Confirmed,otherId,9);
        var late=Make(-30,BookingStatus.AwaitingVerification,clientId,9);
        var lateProof=new Payment { Booking=late, Amount=2000, Status=PaymentStatus.Pending, ProofImagePath=proofPath };
        db.Bookings.Add(due); db.Payments.Add(lateProof); await db.SaveChangesAsync();
        using var scope=factory.Services.CreateScope();
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<int> Archive() { await gate.Task; return await scope.ServiceProvider.GetRequiredService<IHistoryService>().ArchiveDueBookingsAsync(); }
        async Task<HttpResponseMessage> Confirm() { await gate.Task; return await post(owner,"/Payments/Verify/"+lateProof.Id,ownerToken,Array.Empty<(string,string)>()); }
        var archival=Archive(); var confirmation=Confirm(); gate.SetResult();
        await Task.WhenAll(archival,confirmation).WaitAsync(TimeSpan.FromSeconds(45));
        using var confirmationResponse=await confirmation;
        check(confirmationResponse.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Conflict,
            "Archival versus confirmation returns a controlled response");
        var persisted=await db.Bookings.AsNoTracking().Where(b=>b.Id==due.Id||b.Id==late.Id).ToListAsync();
        check(persisted.Count==2 && !(persisted.Single(b=>b.Id==due.Id).Status==BookingStatus.Confirmed
            && persisted.Single(b=>b.Id==late.Id).Status==BookingStatus.Confirmed),
            "Archival versus confirmation cannot leave overlapping confirmed bookings");
        check(await db.BookingTimelines.AsNoTracking().CountAsync(t=>t.BookingId==due.Id && t.EventType==TimelineEventType.BookingCompleted)
                == (persisted.Single(b=>b.Id==due.Id).Status==BookingStatus.Completed ? 1 : 0),
            "Archival race persists completion and timeline atomically");
    }
}
