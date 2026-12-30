using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ChannelApiKeyPolicy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ChannelAgent",
                schema: "openagent",
                table: "third_party_api_keys",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChannelDomain",
                schema: "openagent",
                table: "third_party_api_keys",
                type: "character varying(253)",
                maxLength: 253,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChannelIssuer",
                schema: "openagent",
                table: "third_party_api_keys",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChannelAgent",
                schema: "openagent",
                table: "third_party_api_keys");

            migrationBuilder.DropColumn(
                name: "ChannelDomain",
                schema: "openagent",
                table: "third_party_api_keys");

            migrationBuilder.DropColumn(
                name: "ChannelIssuer",
                schema: "openagent",
                table: "third_party_api_keys");
        }
    }
}
