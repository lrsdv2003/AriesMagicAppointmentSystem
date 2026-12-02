using System.Security.Cryptography;
using System.Text;
using AriesMagicAppointmentSystem.Models;
using AriesMagicAppointmentSystem.Services;

internal static class OriginalPaymentProofVerifierTests
{
    public static async Task RunAsync()
    {
        var root = Path.GetFullPath(Path.Combine(".tmp-owner-build", "proof-integrity-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(Path.Combine(root, "payments"));
        string Stored() => "payments/" + Guid.NewGuid().ToString("N") + ".png";
        async Task Write(string stored, byte[] bytes) => await File.WriteAllBytesAsync(Path.Combine(root, stored.Replace('/', Path.DirectorySeparatorChar)), bytes);
        void Check(bool ok, string label)
        {
            if (!ok) throw new Exception("ORIGINAL PROOF CHECK FAILED: " + label);
            Console.WriteLine("PASS: " + label);
        }
        var bytes = Encoding.UTF8.GetBytes("synthetic-original-payment-proof");
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var first = Stored(); var second = Stored(); var current = Stored();
        await Write(first, bytes);
        await Write(second, Encoding.UTF8.GetBytes("synthetic-second-proof"));
        await Write(current, Encoding.UTF8.GetBytes("synthetic-current-proof"));
        Check(await OriginalPaymentProofVerifier.CaptureSha256Async(first, root) == hash,
            "Initial acceptance captures the exact private receipt bytes");
        Check(await OriginalPaymentProofVerifier.CaptureSha256Async("payments/../outside.png", root) is null,
            "Receipt hash capture rejects traversal keys");
        var empty = Stored(); await Write(empty, Array.Empty<byte>());
        Check(await OriginalPaymentProofVerifier.CaptureSha256Async(empty, root) is null,
            "An empty stored receipt cannot be accepted as evidence");
        var revisions = new[] {
            new PaymentProofRevision { Id = 10, PaymentId = 42, ProofImagePath = second },
            new PaymentProofRevision { Id = 2, PaymentId = 42, ProofImagePath = first }
        };
        Task<OriginalPaymentProofVerifier.Result> verify(int id, string path, IReadOnlyCollection<PaymentProofRevision> saved, string digest, string storage, string? accepted = null)
            => OriginalPaymentProofVerifier.VerifyAsync(id, path, saved, accepted ?? first, digest, storage);
        Check(await verify(42, first, Array.Empty<PaymentProofRevision>(), hash, root) == OriginalPaymentProofVerifier.Result.Match,
            "Current private proof matches when no replacement exists");
        Check(await verify(42, current, revisions, hash, root) == OriginalPaymentProofVerifier.Result.Match,
            "Original retained revision matches after multiple replacements regardless of enumeration order");
        var currentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-current-proof")));
        Check(await verify(42, current, revisions, currentHash, root) == OriginalPaymentProofVerifier.Result.Mismatch,
            "Replacement bytes cannot inherit the original receipt timestamp");
        Check(await verify(42, current, revisions, new string('0', 64), root) == OriginalPaymentProofVerifier.Result.Mismatch,
            "Changed bytes are rejected");
        Check(await verify(42, current, revisions, "not-a-hash", root) == OriginalPaymentProofVerifier.Result.InvalidEvidence,
            "Malformed hash is rejected");
        Check(await verify(42, "payments/../outside.png", Array.Empty<PaymentProofRevision>(), hash, root) == OriginalPaymentProofVerifier.Result.InvalidEvidence,
            "Non-private and traversal paths are rejected");
        var missing = Stored();
        Check(await verify(42, missing, Array.Empty<PaymentProofRevision>(), hash, root, missing) == OriginalPaymentProofVerifier.Result.Unavailable,
            "Missing original proof fails closed");
        Check(await OriginalPaymentProofVerifier.VerifyAsync(42, first, Array.Empty<PaymentProofRevision>(), null, hash, root) == OriginalPaymentProofVerifier.Result.InvalidEvidence,
            "A keyless historical claim cannot be resolved by guessing its original proof");
        Check(await verify(42, current, Array.Empty<PaymentProofRevision>(), hash, root) == OriginalPaymentProofVerifier.Result.InvalidEvidence,
            "Original key must link to the current payment or one of its revisions");
        Check(await verify(42, current, new[] { new PaymentProofRevision { Id = 2, PaymentId = 99, ProofImagePath = first } }, hash, root) == OriginalPaymentProofVerifier.Result.InvalidEvidence,
            "Another payment's revision cannot be substituted");
        Check(await verify(42, current, new[] { revisions[0], revisions[0] }, hash, root) == OriginalPaymentProofVerifier.Result.InvalidEvidence,
            "Duplicate revision IDs cannot establish original proof order");
        Check(await verify(42, first, new[] { revisions[1] }, hash, root) == OriginalPaymentProofVerifier.Result.InvalidEvidence,
            "Current and archived proof cannot silently refer to the same storage key");
        Console.WriteLine("RETAINED SYNTHETIC PROOF FIXTURES: " + root);
        Console.WriteLine("SUCCESS: original payment proof verifier checks passed.");
    }
}
