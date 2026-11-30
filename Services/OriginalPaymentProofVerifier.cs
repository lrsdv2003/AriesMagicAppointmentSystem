using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AriesMagicAppointmentSystem.Models;

namespace AriesMagicAppointmentSystem.Services;

/// <summary>
/// Checks the originally submitted proof against the hash captured at acceptance.
/// This helper neither verifies payment authenticity nor changes payment state.
/// It is not registered or connected to the payment workflow.
/// </summary>
public static class OriginalPaymentProofVerifier
{
    public enum Result { Match, Mismatch, Unavailable, InvalidEvidence }

    // New private proofs are saved by PaymentsController as payments/{32 hex}.{extension}.
    // In particular this excludes legacy public uploads and paths from outside that store.
    private static readonly Regex PrivatePaymentPath = new(
        @"\Apayments/[0-9a-f]{32}\.(jpg|jpeg|png|webp)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool IsPrivateKey(string? value) => value is not null && PrivatePaymentPath.IsMatch(value);

    /// <summary>
    /// The caller MUST supply a stable SQL snapshot for the payment and its revisions.
    /// The immutable accepted key must be the current proof or a retained revision
    /// belonging to this payment. A missing key or missing linkage fails closed.
    /// The configured root must be protected from untrusted filesystem writers.
    /// </summary>
    public static async Task<Result> VerifyAsync(int paymentId, string? currentStoredPath,
        IReadOnlyCollection<PaymentProofRevision> completeRevisions, string? acceptedStoredPath, string? expectedSha256,
        string financialProofRoot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completeRevisions);
        if (paymentId <= 0 || string.IsNullOrWhiteSpace(financialProofRoot)
            || !IsPrivateKey(currentStoredPath) || !IsPrivateKey(acceptedStoredPath)
            || expectedSha256 is null || expectedSha256.Length != 64)
            return Result.InvalidEvidence;

        byte[] expected;
        try { expected = Convert.FromHexString(expectedSha256); }
        catch (FormatException) { return Result.InvalidEvidence; }
        if (expected.Length != SHA256.HashSizeInBytes) return Result.InvalidEvidence;

        if (completeRevisions.Any(r => r.PaymentId != paymentId || r.Id <= 0
                || !IsPrivateKey(r.ProofImagePath))
            || completeRevisions.Select(r => r.Id).Distinct().Count() != completeRevisions.Count
            || completeRevisions.Select(r => r.ProofImagePath).Append(currentStoredPath)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count() != completeRevisions.Count + 1)
            return Result.InvalidEvidence;

        if (!string.Equals(acceptedStoredPath, currentStoredPath, StringComparison.Ordinal)
            && !completeRevisions.Any(r => string.Equals(r.ProofImagePath, acceptedStoredPath, StringComparison.Ordinal)))
            return Result.InvalidEvidence;
        try
        {
            var actual = await CaptureSha256Async(acceptedStoredPath!, financialProofRoot, cancellationToken);
            if (actual is null) return Result.InvalidEvidence;
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(actual), expected) ? Result.Match : Result.Mismatch;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Result.Unavailable;
        }
    }

    /// <summary>
    /// Capture the exact stored receipt bytes at initial acceptance. Invalid keys,
    /// substituted files and invalid lengths return null; storage errors propagate
    /// so the enclosing admission transaction cannot commit incomplete evidence.
    /// The caller must control the private storage root and hold schedule locks.
    /// </summary>
    public static async Task<string?> CaptureSha256Async(string storedPath, string financialProofRoot,
        CancellationToken cancellationToken = default)
    {
        if (!IsPrivateKey(storedPath) || string.IsNullOrWhiteSpace(financialProofRoot)) return null;
        var root = Path.GetFullPath(financialProofRoot);
        var paymentDirectory = Path.Combine(root, "payments");
        var file = Path.Combine(paymentDirectory, storedPath["payments/".Length..]);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(paymentDirectory) & FileAttributes.ReparsePoint) != 0
            || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return null;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > 5 * 1024 * 1024) return null;
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
    }

}
