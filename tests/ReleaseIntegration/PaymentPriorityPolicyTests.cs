using AriesMagicAppointmentSystem.Services;

internal static class PaymentPriorityPolicyTests
{
    public static void Run()
    {
        var checks = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new Exception("PAYMENT PRIORITY FAILED: " + label);
            checks++;
            Console.WriteLine("PASS: " + label);
        }
        var options = new PaymentPriorityOptions();
        var policy = new PaymentPriorityPolicy(options);
        var transaction = new DateTimeOffset(2026, 11, 28, 2, 0, 0, TimeSpan.Zero);
        Check(options.ReceiptSubmissionWindow == TimeSpan.FromMinutes(30)
            && options.CompetitionWindow == TimeSpan.FromMinutes(30), "Both configured policy windows default to 30 minutes");
        Check(policy.ReceiptDeadlineUtc(transaction) == transaction.AddMinutes(30), "Individual deadline is 30 minutes after verified transaction");
        Check(policy.IsReceiptTimely(transaction, transaction.AddMinutes(30)), "Receipt at its individual deadline is timely");
        Check(!policy.IsReceiptTimely(transaction, transaction.AddMinutes(30).AddTicks(1)), "Receipt immediately after its individual deadline is late");
        Check(!policy.IsReceiptTimely(transaction, transaction.AddTicks(-1)), "Receipt cannot be accepted before the verified transaction");
        Check(policy.IsReceiptTimely(DateTimeOffset.MaxValue.AddMinutes(-1), DateTimeOffset.MaxValue),
            "Receipt eligibility avoids overflow for representable instants near the date limit");

        var cutoff = transaction.AddMinutes(10);
        Check(policy.IsEligibleForBooking(transaction, transaction.AddMinutes(20), cutoff),
            "Payment before the booking cutoff remains eligible when receipt arrives after cutoff but within 30 minutes");
        Check(policy.IsEligibleForBooking(cutoff, cutoff.AddMinutes(30), cutoff),
            "Payment exactly at cutoff and receipt exactly at its deadline are eligible");
        Check(!policy.IsEligibleForBooking(cutoff.AddTicks(1), cutoff.AddMinutes(1), cutoff),
            "Payment after cutoff is ineligible even with a timely receipt");
        Check(!policy.IsEligibleForBooking(transaction, transaction.AddMinutes(30).AddTicks(1), cutoff),
            "Payment before cutoff does not excuse a late receipt");
        Check(!policy.IsEligibleForBooking(cutoff.AddHours(-24).AddTicks(-1), cutoff.AddHours(-24), cutoff),
            "Payment before Staff approval is ineligible");
        Check(policy.LatestPossibleReceiptUtc(cutoff) == cutoff.AddMinutes(30),
            "Latest possible receipt instant does not change the payment cutoff");

        var opened = transaction.AddMinutes(10);
        var close = policy.CompetitionCloseUtc(opened);
        Check(close == opened.AddMinutes(30), "Competition closes 30 minutes after first accepted claim");
        Check(policy.CompetitionCloseUtc(opened.AddMinutes(29), close) == close,
            "Later receipts and replacement calls do not extend a persisted competition cutoff");
        Check(PaymentPriorityPolicy.IsWithinCompetition(opened, close, opened), "Opening claim belongs to the competition");
        Check(PaymentPriorityPolicy.IsWithinCompetition(opened, close, close.AddTicks(-1)), "Claim just before closing belongs to the competition");
        Check(!PaymentPriorityPolicy.IsWithinCompetition(opened, close, close), "Claim at the competition closing instant is outside the window");
        Check(!PaymentPriorityPolicy.IsWithinCompetition(opened, close, opened.AddTicks(-1)), "Claim before the competition opened is outside that window");

        // Client 1 paid earlier, but Client 2 uploaded first; the earlier transaction wins.
        var ordered = policy.OrderTimelyVerifiedClaims(new[] {
            new VerifiedPaymentPriority(transaction.AddMinutes(5), transaction.AddMinutes(10), 2),
            new VerifiedPaymentPriority(transaction, transaction.AddMinutes(20), 1),
            new VerifiedPaymentPriority(transaction, transaction.AddMinutes(31), 3)
        }).Select(c => c.PaymentId).ToArray();
        Check(ordered.SequenceEqual(new long[] { 1, 2 }), "Earlier verified transaction outranks earlier upload and late claims are excluded");
        var ties = policy.OrderTimelyVerifiedClaims(new[] {
            new VerifiedPaymentPriority(transaction, transaction.AddMinutes(11), 8),
            new VerifiedPaymentPriority(transaction, transaction.AddMinutes(10), 9),
            new VerifiedPaymentPriority(transaction, transaction.AddMinutes(10), 4),
            new VerifiedPaymentPriority(transaction, transaction.AddMinutes(10), 0)
        }).Select(c => c.PaymentId).ToArray();
        Check(ties.SequenceEqual(new long[] { 4, 9, 8 }), "Ties use accepted receipt instant and stable positive payment identifier");
        var manila = transaction.ToOffset(TimeSpan.FromHours(8));
        Check(policy.ReceiptDeadlineUtc(manila) == transaction.AddMinutes(30)
            && policy.IsReceiptTimely(manila, transaction.AddMinutes(30)),
            "Explicit Philippine and UTC offsets represent the same instants");

        var custom = new PaymentPriorityPolicy(new PaymentPriorityOptions {
            ReceiptSubmissionWindow = TimeSpan.FromMinutes(12), CompetitionWindow = TimeSpan.FromMinutes(17) });
        Check(custom.ReceiptDeadlineUtc(transaction) == transaction.AddMinutes(12)
            && custom.CompetitionCloseUtc(opened) == opened.AddMinutes(17), "Durations can be configured independently");
        options.ReceiptSubmissionWindow = TimeSpan.FromMinutes(5);
        Check(policy.ReceiptDeadlineUtc(transaction) == transaction.AddMinutes(30), "Constructed policy is stable if mutable options are later changed");
        var invalidRejected = false;
        try { _ = new PaymentPriorityPolicy(new PaymentPriorityOptions { CompetitionWindow = TimeSpan.Zero }); }
        catch (ArgumentOutOfRangeException) { invalidRejected = true; }
        Check(invalidRejected, "Invalid nonpositive duration is rejected");
        Console.WriteLine($"SUCCESS: {checks} deterministic payment-priority policy checks passed.");
    }
}
