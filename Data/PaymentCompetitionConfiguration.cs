using AriesMagicAppointmentSystem.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AriesMagicAppointmentSystem.Data;

internal static class PaymentCompetitionConfiguration
{
    public static void Configure(ModelBuilder builder)
    {
        // SQL datetime2 does not retain DateTime.Kind; all values in these columns
        // represent UTC, and are reconstituted as such when read.
        var utc = new ValueConverter<DateTime, DateTime>(
            value => value,
            value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

        builder.Entity<PaymentPriorityClaim>(entity =>
        {
            entity.HasKey(x => x.PaymentId);
            entity.Property(x => x.PaymentId).ValueGeneratedNever();
            entity.HasOne(x => x.Payment).WithOne()
                .HasForeignKey<PaymentPriorityClaim>(x => x.PaymentId).OnDelete(DeleteBehavior.NoAction);
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.Property(x => x.ReceiptAcceptedAtUtc).HasConversion(utc).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.AcceptedProofSha256).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.AcceptedProofStoredPath).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.PolicyVersion).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.SubmissionWindowSeconds).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.VerifiedTransactionAtUtc).HasConversion(utc);
            entity.Property(x => x.SubmissionDeadlineUtc).HasConversion(utc);
            entity.Property(x => x.VerifiedAtUtc).HasConversion(utc);
            entity.Property(x => x.AllocatedAtUtc).HasConversion(utc);
            entity.HasIndex(x => new { x.Allocation, x.Eligibility, x.VerifiedTransactionAtUtc, x.ReceiptAcceptedAtUtc });
            entity.HasIndex(x => x.VerifiedReference).IsUnique()
                .HasFilter("[VerifiedReference] IS NOT NULL AND [Eligibility] = 'Eligible'");
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("CK_PaymentClaim_Policy", "[PolicyVersion] > 0 AND [SubmissionWindowSeconds] > 0");
                t.HasCheckConstraint("CK_PaymentClaim_Eligibility", "[Eligibility] IN ('Unresolved','Eligible','Late','Invalid','Duplicate')");
                t.HasCheckConstraint("CK_PaymentClaim_Allocation", "[Allocation] IN ('Pending','Winner','Lost','Resolution')");
                t.HasCheckConstraint("CK_PaymentClaim_Evidence", "[Eligibility] NOT IN ('Eligible','Late') OR ([VerifiedTransactionAtUtc] IS NOT NULL AND [SubmissionDeadlineUtc] IS NOT NULL AND [VerifiedAtUtc] IS NOT NULL AND [VerifiedByUserId] IS NOT NULL AND LEN([VerifiedByUserId]) > 0 AND [VerificationSource] IS NOT NULL AND LEN([VerificationSource]) > 0 AND [VerifiedReference] IS NOT NULL AND LEN([VerifiedReference]) > 0 AND [AcceptedProofSha256] IS NOT NULL AND LEN([AcceptedProofSha256]) = 64)");
                t.HasCheckConstraint("CK_PaymentClaim_OriginalProofKey", "[AcceptedProofStoredPath] IS NULL OR (LEN([AcceptedProofStoredPath]) > 9 AND LEFT([AcceptedProofStoredPath], 9) = N'payments/')");
                t.HasCheckConstraint("CK_PaymentClaim_Winner", "[Allocation] <> 'Winner' OR ([Eligibility] = 'Eligible' AND [AllocatedAtUtc] IS NOT NULL)");
            });
        });

        builder.Entity<PaymentCompetitionWindow>(entity =>
        {
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.HasOne(x => x.SeedClaim).WithMany().HasForeignKey(x => x.SeedPaymentId).OnDelete(DeleteBehavior.NoAction);
            entity.HasIndex(x => x.SeedPaymentId).IsUnique();
            entity.HasIndex(x => new { x.State, x.ClosesAtUtc });
            entity.Property(x => x.RowVersion).IsRowVersion();
            entity.Property(x => x.SeedPaymentId).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.OpenedAtUtc).HasConversion(utc).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.ClosesAtUtc).HasConversion(utc).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
            entity.Property(x => x.ResolvedAtUtc).HasConversion(utc);
            entity.ToTable(t =>
            {
                t.HasCheckConstraint("CK_PaymentCompetitionWindow_Dates", "[ClosesAtUtc] > [OpenedAtUtc]");
                t.HasCheckConstraint("CK_PaymentCompetitionWindow_State", "[State] IN ('Open','AwaitingReview','Resolved')");
                t.HasCheckConstraint("CK_PaymentCompetitionWindow_Resolved", "[State] <> 'Resolved' OR [ResolvedAtUtc] IS NOT NULL");
            });
        });

        builder.Entity<PaymentCompetitionMember>(entity =>
        {
            entity.HasKey(x => new { x.WindowId, x.PaymentId });
            entity.HasOne(x => x.Window).WithMany(x => x.Members).HasForeignKey(x => x.WindowId).OnDelete(DeleteBehavior.NoAction);
            entity.HasOne(x => x.Claim).WithMany(x => x.Memberships).HasForeignKey(x => x.PaymentId).OnDelete(DeleteBehavior.NoAction);
            entity.HasIndex(x => x.PaymentId);
            entity.Property(x => x.JoinedAtUtc).HasConversion(utc).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Throw);
        });
    }
}
