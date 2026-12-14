using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Escalated.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class InboundDeliveryKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DeliveryKey",
                table: "escalated_inbound_emails",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "InternalNote",
                table: "escalated_inbound_emails",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "RejectionReason",
                table: "escalated_inbound_emails",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_escalated_inbound_emails_DeliveryKey",
                table: "escalated_inbound_emails",
                column: "DeliveryKey",
                unique: true,
                filter: "[DeliveryKey] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_escalated_inbound_emails_DeliveryKey",
                table: "escalated_inbound_emails");

            migrationBuilder.DropColumn(
                name: "DeliveryKey",
                table: "escalated_inbound_emails");

            migrationBuilder.DropColumn(
                name: "InternalNote",
                table: "escalated_inbound_emails");

            migrationBuilder.DropColumn(
                name: "RejectionReason",
                table: "escalated_inbound_emails");
        }
    }
}
