using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;

internal static class PaymentCompetitionPlannerTests
{
    public static void Run()
    {
        var origin = new DateTime(2026, 11, 28, 2, 0, 0, DateTimeKind.Utc);
        var first = new PaymentCompetitionWindow { Id = Guid.NewGuid(), SeedPaymentId = 1,
            OpenedAtUtc = origin, ClosesAtUtc = origin.AddMinutes(30) };
        var second = new PaymentCompetitionWindow { Id = Guid.NewGuid(), SeedPaymentId = 2,
            OpenedAtUtc = origin.AddMinutes(20), ClosesAtUtc = origin.AddMinutes(50) };
        PaymentPriorityClaim Claim(int id, int uploadedMinute, int transactionMinute) => new()
        {
            PaymentId = id, ReceiptAcceptedAtUtc = origin.AddMinutes(uploadedMinute),
            SubmissionWindowSeconds = 1800, VerifiedTransactionAtUtc = origin.AddMinutes(transactionMinute),
            SubmissionDeadlineUtc = origin.AddMinutes(transactionMinute + 30), VerifiedAtUtc = origin.AddMinutes(40),
            VerifiedByUserId = "owner", VerificationSource = "Official GCash history", VerifiedReference = $"reference-{id}",
            AcceptedProofSha256 = new string('a', 64), AcceptedProofStoredPath = "payments/" + id.ToString("x32") + ".png",
            Eligibility = PaymentClaimEligibility.Eligible, Allocation = PaymentClaimAllocation.Pending
        };
        var a = Claim(1, 0, -10);
        var c = Claim(2, 20, 10);
        var bridge = Claim(3, 25, -1);
        var claims = new List<PaymentPriorityClaim> { a, c, bridge };
        var members = new List<PaymentCompetitionMember> {
            new() { WindowId = first.Id, PaymentId = 1, JoinedAtUtc = a.ReceiptAcceptedAtUtc },
            new() { WindowId = second.Id, PaymentId = 2, JoinedAtUtc = c.ReceiptAcceptedAtUtc },
            new() { WindowId = first.Id, PaymentId = 3, JoinedAtUtc = bridge.ReceiptAcceptedAtUtc },
            new() { WindowId = second.Id, PaymentId = 3, JoinedAtUtc = bridge.ReceiptAcceptedAtUtc }
        };
        var windows = new[] { first, second };
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("PAYMENT COMPETITION PLANNER FAILED: " + name);
            Console.WriteLine("PASS: " + name);
        }
        var deadlines = Enumerable.Range(1, 6).ToDictionary(id => id, _ => origin.AddHours(12));
        PaymentCompetitionPlanner.Component Analyze(Guid id, IEnumerable<PaymentCompetitionWindow> ws,
            IEnumerable<PaymentPriorityClaim> cs, IEnumerable<PaymentCompetitionMember> ms, DateTime now) =>
            PaymentCompetitionPlanner.Analyze(id, ws, cs, ms, now, deadlines);
        var atFirstClose = Analyze(first.Id, windows, claims, members, origin.AddMinutes(30));
        Check(atFirstClose.IsFrozen && !atFirstClose.ReadyForAllocation && atFirstClose.Windows.Count == 2,
            "Bridging claim freezes both linked windows at the first cutoff without allocating early");
        var joinOpen = PaymentCompetitionAdmissionPlanner.Decide(origin.AddMinutes(26),
            new[] { first.Id, second.Id }, windows, claims, members);
        Check(joinOpen.Action == PaymentCompetitionAdmissionPlanner.Outcome.JoinWindows && joinOpen.WindowIds.Count == 2
            && first.ClosesAtUtc == origin.AddMinutes(30) && second.ClosesAtUtc == origin.AddMinutes(50),
            "Admission can join multiple open windows without extending either cutoff");
        var frozenJoin = PaymentCompetitionAdmissionPlanner.Decide(origin.AddMinutes(30),
            new[] { second.Id }, windows, claims, members);
        Check(frozenJoin.Action == PaymentCompetitionAdmissionPlanner.Outcome.PaymentResolution,
            "A still-open window cannot admit a claim after its connected component freezes");
        var independent = PaymentCompetitionAdmissionPlanner.Decide(origin.AddMinutes(30),
            Array.Empty<Guid>(), windows, claims, members);
        Check(independent.Action == PaymentCompetitionAdmissionPlanner.Outcome.OpenWindow,
            "A genuinely non-conflicting claim can open an independent window");
        var allClosed = Analyze(second.Id, windows, claims, members, origin.AddMinutes(50));
        Check(allClosed.ReadyForAllocation && allClosed.EligibleInPriorityOrder.Select(c => c.PaymentId).SequenceEqual(new[] { 1, 3, 2 }),
            "Closed component orders valid claims by verified transaction regardless of upload or verification order");
        bridge.Eligibility = PaymentClaimEligibility.Unresolved;
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "An unresolved claim holds the closed component for Owner review");
        Check(!PaymentClaimInvestigationPolicy.CanResolve(bridge, PaymentClaimEligibility.Invalid, "Review completed", true, false, true),
            "An investigation cannot close while additional received funds are possible");
        Check(PaymentClaimInvestigationPolicy.CanResolve(bridge, PaymentClaimEligibility.Invalid, "Review completed", true, true, true),
            "A completed Owner investigation with no additional funds can be recorded");
        bridge.Eligibility = PaymentClaimEligibility.Invalid;
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "An invalid label alone does not resolve an investigation or unblock allocation");
        bridge.VerificationSource = PaymentClaimInvestigationPolicy.ResolutionSource;
        bridge.AllocationReason = "Official history reviewed; no additional funds";
        Check(Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "A documented completed investigation can exclude a claim without recording funds");
        bridge.VerifiedByUserId = null;
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "An investigation without an authorized reviewer cannot unblock allocation");
        bridge.VerifiedByUserId = "owner";
        var savedProofKey = bridge.AcceptedProofStoredPath;
        bridge.AcceptedProofStoredPath = null;
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "A historical keyless claim remains unresolved rather than guessing its original proof");
        bridge.AcceptedProofStoredPath = savedProofKey;
        bridge.VerifiedAtUtc = origin.AddMinutes(20);
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "An investigation timestamp before receipt cannot unblock allocation");
        bridge.VerifiedAtUtc = origin.AddMinutes(40);
        bridge.Eligibility = PaymentClaimEligibility.Duplicate;
        bridge.VerifiedReference = null;
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "A duplicate finding without the matched verified reference stays unresolved");
        bridge.VerifiedReference = "reference-3";
        Check(Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "A documented duplicate finding includes the verified reference");
        bridge.VerificationSource = "Official GCash history";
        bridge.AllocationReason = null;
        bridge.Eligibility = PaymentClaimEligibility.Eligible;
        bridge.VerifiedByUserId = null;
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "Eligibility without verified evidence cannot finalize a component");
        bridge.VerifiedByUserId = "owner";
        c.VerifiedTransactionAtUtc = origin.AddMinutes(-15);
        c.SubmissionDeadlineUtc = origin.AddMinutes(15);
        c.Eligibility = PaymentClaimEligibility.Late;
        var withLate = Analyze(first.Id, windows, claims, members, origin.AddMinutes(60));
        Check(withLate.ReadyForAllocation && withLate.EligibleInPriorityOrder.Select(x => x.PaymentId).SequenceEqual(new[] { 1, 3 }),
            "A verified late claim is retained for resolution but cannot win priority");
        c.VerifiedTransactionAtUtc = origin.AddMinutes(10);
        c.SubmissionDeadlineUtc = origin.AddMinutes(40);
        c.Eligibility = PaymentClaimEligibility.Eligible;
        deadlines[2] = origin.AddMinutes(9);
        c.Eligibility = PaymentClaimEligibility.Late;
        var afterPaymentCutoff = Analyze(first.Id, windows, claims, members, origin.AddMinutes(60));
        Check(afterPaymentCutoff.ReadyForAllocation && afterPaymentCutoff.EligibleInPriorityOrder.Select(x => x.PaymentId).SequenceEqual(new[] { 1, 3 }),
            "Timely receipt for a transaction after its booking cutoff resolves as ineligible without stalling other claims");
        c.Eligibility = PaymentClaimEligibility.Eligible;
        Check(!Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "An incorrect eligible label cannot bypass the original booking cutoff");
        deadlines[2] = origin.AddMinutes(10);
        Check(Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "A transaction exactly at the booking cutoff remains eligible");
        Check(!PaymentCompetitionPlanner.Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)).ReadyForAllocation,
            "Missing authoritative booking deadlines prevent allocation");
        var tieA = Claim(4, 26, -1);
        var tieB = Claim(5, 26, -1);
        claims.AddRange(new[] { tieA, tieB });
        members.AddRange(new[] {
            new PaymentCompetitionMember { WindowId = first.Id, PaymentId = 4, JoinedAtUtc = tieA.ReceiptAcceptedAtUtc },
            new PaymentCompetitionMember { WindowId = first.Id, PaymentId = 5, JoinedAtUtc = tieB.ReceiptAcceptedAtUtc }
        });
        var ties = Analyze(first.Id, windows, claims, members, origin.AddMinutes(60));
        Check(ties.EligibleInPriorityOrder.Select(x => x.PaymentId).SequenceEqual(new[] { 1, 3, 4, 5, 2 }),
            "Equal transaction times use receipt time then stable payment ID");
        var lateArrival = Claim(6, 35, 20);
        claims.Add(lateArrival);
        members.Add(new PaymentCompetitionMember { WindowId = second.Id, PaymentId = 6, JoinedAtUtc = lateArrival.ReceiptAcceptedAtUtc });
        var refused = false;
        try { Analyze(first.Id, windows, claims, members, origin.AddMinutes(60)); }
        catch (InvalidOperationException) { refused = true; }
        Check(refused, "A later claim cannot join a still-open window in a frozen component");
        Console.WriteLine("SUCCESS: frozen competition planner checks passed.");
    }
}
