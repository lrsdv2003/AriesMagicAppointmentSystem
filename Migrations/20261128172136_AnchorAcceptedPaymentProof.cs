using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AriesMagicAppointmentSystem.Migrations
{
    /// <inheritdoc />
    public partial class AnchorAcceptedPaymentProof : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AcceptedProofStoredPath",
                table: "PaymentPriorityClaims",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_PaymentClaim_OriginalProofKey",
                table: "PaymentPriorityClaims",
                sql: "[AcceptedProofStoredPath] IS NULL OR (LEN([AcceptedProofStoredPath]) > 9 AND LEFT([AcceptedProofStoredPath], 9) = N'payments/')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_PaymentClaim_OriginalProofKey",
                table: "PaymentPriorityClaims");

            migrationBuilder.DropColumn(
                name: "AcceptedProofStoredPath",
                table: "PaymentPriorityClaims");
        }
    }
}
