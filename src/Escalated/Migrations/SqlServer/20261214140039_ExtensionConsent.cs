using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Escalated.Migrations.SqlServer
{
    /// <inheritdoc />
    public partial class ExtensionConsent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExtensionId",
                table: "escalated_api_tokens",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "escalated_extension_codes",
                columns: table => new
                {
                    Digest = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Challenge = table.Column<string>(type: "nvarchar(43)", maxLength: 43, nullable: false),
                    RedirectUri = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    ExtensionId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    ClientName = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Used = table.Column<bool>(type: "bit", nullable: false),
                    IssuedTokenId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_escalated_extension_codes", x => x.Digest);
                });

            migrationBuilder.CreateIndex(
                name: "IX_escalated_extension_codes_ExpiresAt",
                table: "escalated_extension_codes",
                column: "ExpiresAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "escalated_extension_codes");

            migrationBuilder.DropColumn(
                name: "ExtensionId",
                table: "escalated_api_tokens");
        }
    }
}
