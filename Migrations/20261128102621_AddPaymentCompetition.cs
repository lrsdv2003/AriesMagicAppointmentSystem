using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AriesMagicAppointmentSystem.Migrations
{
    /// <inheritdoc />
    public partial class AddPaymentCompetition : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentPriorityClaims",
                columns: table => new
                {
                    PaymentId = table.Column<int>(type: "int", nullable: false),
                    PolicyVersion = table.Column<int>(type: "int", nullable: false),
                    ReceiptAcceptedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    AcceptedProofSha256 = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    SubmissionWindowSeconds = table.Column<int>(type: "int", nullable: false),
                    VerifiedTransactionAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    SubmissionDeadlineUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    VerifiedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    VerifiedByUserId = table.Column<string>(type: "nvarchar(450)", maxLength: 450, nullable: true),
                    VerificationSource = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    VerifiedReference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Eligibility = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    Allocation = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    AllocatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    AllocationReason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentPriorityClaims", x => x.PaymentId);
                    table.CheckConstraint("CK_PaymentClaim_Allocation", "[Allocation] IN ('Pending','Winner','Lost','Resolution')");
                    table.CheckConstraint("CK_PaymentClaim_Eligibility", "[Eligibility] IN ('Unresolved','Eligible','Late','Invalid','Duplicate')");
                    table.CheckConstraint("CK_PaymentClaim_Evidence", "[Eligibility] NOT IN ('Eligible','Late') OR ([VerifiedTransactionAtUtc] IS NOT NULL AND [SubmissionDeadlineUtc] IS NOT NULL AND [VerifiedAtUtc] IS NOT NULL AND [VerifiedByUserId] IS NOT NULL AND LEN([VerifiedByUserId]) > 0 AND [VerificationSource] IS NOT NULL AND LEN([VerificationSource]) > 0 AND [VerifiedReference] IS NOT NULL AND LEN([VerifiedReference]) > 0 AND [AcceptedProofSha256] IS NOT NULL AND LEN([AcceptedProofSha256]) = 64)");
                    table.CheckConstraint("CK_PaymentClaim_Policy", "[PolicyVersion] > 0 AND [SubmissionWindowSeconds] > 0");
                    table.CheckConstraint("CK_PaymentClaim_Winner", "[Allocation] <> 'Winner' OR ([Eligibility] = 'Eligible' AND [AllocatedAtUtc] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_PaymentPriorityClaims_Payments_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "Payments",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "PaymentCompetitionWindows",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    SeedPaymentId = table.Column<int>(type: "int", nullable: false),
                    OpenedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ClosesAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    State = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    ResolvedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentCompetitionWindows", x => x.Id);
                    table.CheckConstraint("CK_PaymentCompetitionWindow_Dates", "[ClosesAtUtc] > [OpenedAtUtc]");
                    table.CheckConstraint("CK_PaymentCompetitionWindow_Resolved", "[State] <> 'Resolved' OR [ResolvedAtUtc] IS NOT NULL");
                    table.CheckConstraint("CK_PaymentCompetitionWindow_State", "[State] IN ('Open','AwaitingReview','Resolved')");
                    table.ForeignKey(
                        name: "FK_PaymentCompetitionWindows_PaymentPriorityClaims_SeedPaymentId",
                        column: x => x.SeedPaymentId,
                        principalTable: "PaymentPriorityClaims",
                        principalColumn: "PaymentId");
                });

            migrationBuilder.CreateTable(
                name: "PaymentCompetitionMembers",
                columns: table => new
                {
                    WindowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    PaymentId = table.Column<int>(type: "int", nullable: false),
                    JoinedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentCompetitionMembers", x => new { x.WindowId, x.PaymentId });
                    table.ForeignKey(
                        name: "FK_PaymentCompetitionMembers_PaymentCompetitionWindows_WindowId",
                        column: x => x.WindowId,
                        principalTable: "PaymentCompetitionWindows",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_PaymentCompetitionMembers_PaymentPriorityClaims_PaymentId",
                        column: x => x.PaymentId,
                        principalTable: "PaymentPriorityClaims",
                        principalColumn: "PaymentId");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentCompetitionMembers_PaymentId",
                table: "PaymentCompetitionMembers",
                column: "PaymentId");

            migrationBuilder.CreateIndex(
                name: "IX_PaymentCompetitionWindows_SeedPaymentId",
                table: "PaymentCompetitionWindows",
                column: "SeedPaymentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PaymentCompetitionWindows_State_ClosesAtUtc",
                table: "PaymentCompetitionWindows",
                columns: new[] { "State", "ClosesAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentPriorityClaims_Allocation_Eligibility_VerifiedTransactionAtUtc_ReceiptAcceptedAtUtc",
                table: "PaymentPriorityClaims",
                columns: new[] { "Allocation", "Eligibility", "VerifiedTransactionAtUtc", "ReceiptAcceptedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentPriorityClaims_VerifiedReference",
                table: "PaymentPriorityClaims",
                column: "VerifiedReference",
                unique: true,
                filter: "[VerifiedReference] IS NOT NULL AND [Eligibility] = 'Eligible'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentCompetitionMembers");

            migrationBuilder.DropTable(
                name: "PaymentCompetitionWindows");

            migrationBuilder.DropTable(
                name: "PaymentPriorityClaims");
        }
    }
}
