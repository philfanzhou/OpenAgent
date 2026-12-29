using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ApiKeyEncryptedPlain : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EncryptedKey",
                schema: "openagent",
                table: "third_party_api_keys",
                type: "character varying(1024)",
                maxLength: 1024,
                nullable: true);

            migrationBuilder.UpdateData(
                schema: "openagent",
                table: "third_party_api_keys",
                keyColumn: "ApiKeyId",
                keyValue: "demo-partner-a",
                column: "EncryptedKey",
                value: null);

            migrationBuilder.UpdateData(
                schema: "openagent",
                table: "third_party_api_keys",
                keyColumn: "ApiKeyId",
                keyValue: "demo-partner-b",
                column: "EncryptedKey",
                value: null);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EncryptedKey",
                schema: "openagent",
                table: "third_party_api_keys");
        }
    }
}
