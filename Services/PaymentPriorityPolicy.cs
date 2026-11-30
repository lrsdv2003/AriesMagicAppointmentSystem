namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Timing options for the proposed payment-priority policy. These options do not
/// activate the policy; callers must persist the applicable version and cutoffs.
/// </summary>
public sealed class PaymentPriorityOptions
{
    public TimeSpan ReceiptSubmissionWindow { get; set; } = TimeSpan.FromMinutes(30);
    public TimeSpan CompetitionWindow { get; set; } = TimeSpan.FromMinutes(30);
}

/// <summary>
/// A claim whose transaction time has already been verified by an authorized
/// reviewer. OCR or client-provided time alone is not a verified transaction.
/// </summary>
public sealed record VerifiedPaymentPriority(
    DateTimeOffset TransactionAt,
    DateTimeOffset ReceiptAcceptedAt,
    long PaymentId);

/// <summary>
/// Pure timing and ordering rules. This class does not verify receipts, create
/// competitions, decide schedule conflicts, or persist any data.
/// </summary>
public sealed class PaymentPriorityPolicy
{
    public TimeSpan ReceiptSubmissionWindow { get; }
    public TimeSpan CompetitionWindow { get; }

    public PaymentPriorityPolicy(PaymentPriorityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.ReceiptSubmissionWindow <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "The receipt submission window must be positive.");
        if (options.CompetitionWindow <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "The competition window must be positive.");
        ReceiptSubmissionWindow = options.ReceiptSubmissionWindow;
        CompetitionWindow = options.CompetitionWindow;
    }

    /// <summary>The individual deadline is inclusive and based on the verified transaction instant.</summary>
    public DateTimeOffset ReceiptDeadlineUtc(DateTimeOffset verifiedTransactionAt) =>
        verifiedTransactionAt.ToUniversalTime().Add(ReceiptSubmissionWindow);

    /// <summary>
    /// A receipt cannot precede the transaction, and one received exactly at
    /// its individual deadline remains eligible for further review.
    /// </summary>
    public bool IsReceiptTimely(DateTimeOffset verifiedTransactionAt, DateTimeOffset receiptAcceptedAt)
    {
        var transactionUtc = verifiedTransactionAt.ToUniversalTime();
        var acceptedUtc = receiptAcceptedAt.ToUniversalTime();
        // Subtraction avoids overflowing a deadline near DateTimeOffset.MaxValue.
        return acceptedUtc >= transactionUtc && acceptedUtc - transactionUtc <= ReceiptSubmissionWindow;
    }

    /// <summary>
    /// Both deadlines are inclusive. A payment made during the original Staff-approved
    /// 24-hour window can be submitted after that window, but never after its own
    /// receipt deadline. Callers must use the immutable booking deadline from SQL.
    /// </summary>
    public bool IsEligibleForBooking(DateTimeOffset verifiedTransactionAt,
        DateTimeOffset receiptAcceptedAt, DateTimeOffset bookingPaymentDeadline)
    {
        var deadline = bookingPaymentDeadline.ToUniversalTime();
        var transaction = verifiedTransactionAt.ToUniversalTime();
        return transaction <= deadline && deadline - transaction <= TimeSpan.FromHours(24)
            && IsReceiptTimely(transaction, receiptAcceptedAt);
    }

    /// <summary>
    /// Latest possible receipt admission instant, not an extension of the payment
    /// window. Actual eligibility must still be established by Owner verification.
    /// </summary>
    public DateTimeOffset LatestPossibleReceiptUtc(DateTimeOffset bookingPaymentDeadline) =>
        bookingPaymentDeadline.ToUniversalTime().Add(ReceiptSubmissionWindow);

    /// <summary>
    /// Retains an already-persisted closing instant; subsequent submissions or
    /// replacements must not reopen or extend it. Its atomic persistence is the caller's responsibility.
    /// </summary>
    public DateTimeOffset CompetitionCloseUtc(DateTimeOffset firstReceiptAcceptedAt, DateTimeOffset? existingCloseAt = null) =>
        existingCloseAt?.ToUniversalTime() ?? firstReceiptAcceptedAt.ToUniversalTime().Add(CompetitionWindow);

    /// <summary>Competition membership closes at the cutoff, unlike the inclusive individual deadline.</summary>
    public static bool IsWithinCompetition(DateTimeOffset firstReceiptAcceptedAt,
        DateTimeOffset persistedCloseAt, DateTimeOffset receiptAcceptedAt)
    {
        var openedUtc = firstReceiptAcceptedAt.ToUniversalTime();
        var closeUtc = persistedCloseAt.ToUniversalTime();
        var acceptedUtc = receiptAcceptedAt.ToUniversalTime();
        return closeUtc > openedUtc && acceptedUtc >= openedUtc && acceptedUtc < closeUtc;
    }

    /// <summary>
    /// Orders already-reviewed and timely claims. Callers must separately check
    /// conflict membership, competition cutoff, receipt authenticity and duplicate references.
    /// </summary>
    public IEnumerable<VerifiedPaymentPriority> OrderTimelyVerifiedClaims(IEnumerable<VerifiedPaymentPriority> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        return claims.Where(c => c.PaymentId > 0 && IsReceiptTimely(c.TransactionAt, c.ReceiptAcceptedAt))
            .OrderBy(c => c.TransactionAt.ToUniversalTime())
            .ThenBy(c => c.ReceiptAcceptedAt.ToUniversalTime())
            .ThenBy(c => c.PaymentId);
    }
}
