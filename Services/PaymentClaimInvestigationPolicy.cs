using AriesMagicAppointmentSystem.Models;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Conditions for closing an investigation as ineligible without recording new funds.
/// This does not verify a payment or issue a refund. The Owner must compare the
/// official transaction history and confirm that no additional funds were received.
/// </summary>
public static class PaymentClaimInvestigationPolicy
{
    public const string ResolutionSource = "OwnerOfficialHistoryNoAdditionalFunds";

    public static bool CanResolve(PaymentPriorityClaim claim, string classification, string? reason,
        bool officialHistoryReviewed, bool noAdditionalFundsReceived, bool investigationComplete)
    {
        return claim.Eligibility == PaymentClaimEligibility.Unresolved
            && claim.Allocation == PaymentClaimAllocation.Pending
            && (classification == PaymentClaimEligibility.Invalid || classification == PaymentClaimEligibility.Duplicate)
            && !string.IsNullOrWhiteSpace(reason) && reason.Trim().Length is >= 10 and <= 1000
            && officialHistoryReviewed && noAdditionalFundsReceived && investigationComplete;
    }

    // A database flag alone is insufficient to unblock other claims. Only a
    // completed Owner investigation, recorded with its explanation, can do so.
    public static bool HasResolvedEvidence(PaymentPriorityClaim claim, DateTime nowUtc) =>
        claim.Eligibility is PaymentClaimEligibility.Invalid or PaymentClaimEligibility.Duplicate
        && claim.Allocation == PaymentClaimAllocation.Pending
        && claim.VerifiedAtUtc is DateTime verifiedAt && verifiedAt <= nowUtc
        && verifiedAt >= claim.ReceiptAcceptedAtUtc
        && !string.IsNullOrWhiteSpace(claim.VerifiedByUserId)
        && claim.VerificationSource == ResolutionSource
        && !string.IsNullOrWhiteSpace(claim.AllocationReason)
        && claim.AllocationReason.Trim().Length >= 10
        && (claim.Eligibility != PaymentClaimEligibility.Duplicate || !string.IsNullOrWhiteSpace(claim.VerifiedReference));
}
