using System.ComponentModel.DataAnnotations;

namespace AriesMagicAppointmentSystem.Models;

/// <summary>
/// New-policy evidence and allocation for one payment. Historical payments have no
/// claim; their existing priority and verified financial records are not rewritten.
/// All timestamp fields are UTC and must be supplied by the server or an authorized
/// Owner verifying the official GCash transaction history.
/// </summary>
public sealed class PaymentPriorityClaim
{
    public int PaymentId { get; set; }
    public Payment Payment { get; set; } = null!;
    public int PolicyVersion { get; set; } = 1;
    public DateTime ReceiptAcceptedAtUtc { get; set; }
    // Hash of the original accepted proof; a later replacement must not inherit
    // the original submission time without an authorized evidence review.
    [MaxLength(64)] public string? AcceptedProofSha256 { get; set; }
    // Canonical private storage key for the original receipt; never a public URL or physical path.
    // Null is reserved for pre-existing draft claims that require manual reconciliation.
    [MaxLength(500)] public string? AcceptedProofStoredPath { get; set; }
    public int SubmissionWindowSeconds { get; set; } = 1800;
    public DateTime? VerifiedTransactionAtUtc { get; set; }
    public DateTime? SubmissionDeadlineUtc { get; set; }
    public DateTime? VerifiedAtUtc { get; set; }
    [MaxLength(450)] public string? VerifiedByUserId { get; set; }
    [MaxLength(100)] public string? VerificationSource { get; set; }
    [MaxLength(100)] public string? VerifiedReference { get; set; }
    [MaxLength(24)] public string Eligibility { get; set; } = PaymentClaimEligibility.Unresolved;
    [MaxLength(24)] public string Allocation { get; set; } = PaymentClaimAllocation.Pending;
    public DateTime? AllocatedAtUtc { get; set; }
    [MaxLength(1000)] public string? AllocationReason { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = Array.Empty<byte>();
    public ICollection<PaymentCompetitionMember> Memberships { get; set; } = new List<PaymentCompetitionMember>();
}

public static class PaymentClaimEligibility
{
    public const string Unresolved = "Unresolved";
    public const string Eligible = "Eligible";
    public const string Late = "Late";
    public const string Invalid = "Invalid";
    public const string Duplicate = "Duplicate";
}

public static class PaymentClaimAllocation
{
    public const string Pending = "Pending";
    public const string Winner = "Winner";
    public const string Lost = "Lost";
    public const string Resolution = "Resolution";
}

/// <summary>
/// A fixed persisted competition window. A claim may belong to more than one
/// window when actual schedule conflicts bridge overlapping competitions.
/// </summary>
public sealed class PaymentCompetitionWindow
{
    public Guid Id { get; set; }
    public int SeedPaymentId { get; set; }
    public PaymentPriorityClaim SeedClaim { get; set; } = null!;
    public DateTime OpenedAtUtc { get; set; }
    public DateTime ClosesAtUtc { get; set; }
    [MaxLength(24)] public string State { get; set; } = PaymentCompetitionState.Open;
    public DateTime? ResolvedAtUtc { get; set; }
    [Timestamp] public byte[] RowVersion { get; set; } = Array.Empty<byte>();
    public ICollection<PaymentCompetitionMember> Members { get; set; } = new List<PaymentCompetitionMember>();
}

public static class PaymentCompetitionState
{
    public const string Open = "Open";
    public const string AwaitingReview = "AwaitingReview";
    public const string Resolved = "Resolved";
}

/// <summary>A claim's persisted membership in one specific fixed window.</summary>
public sealed class PaymentCompetitionMember
{
    public Guid WindowId { get; set; }
    public PaymentCompetitionWindow Window { get; set; } = null!;
    public int PaymentId { get; set; }
    public PaymentPriorityClaim Claim { get; set; } = null!;
    public DateTime JoinedAtUtc { get; set; }
}
