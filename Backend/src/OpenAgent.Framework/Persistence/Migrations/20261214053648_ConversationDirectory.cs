using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ConversationDirectory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Archived",
                schema: "openagent",
                table: "conversations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "Favorite",
                schema: "openagent",
                table: "conversations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ManualTitle",
                schema: "openagent",
                table: "conversations",
                type: "character varying(512)",
                maxLength: 512,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Pinned",
                schema: "openagent",
                table: "conversations",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateIndex(
                name: "IX_conversations_TenantId_UserId_Archived_Pinned_LastMessageAt~",
                schema: "openagent",
                table: "conversations",
                columns: new[] { "TenantId", "UserId", "Archived", "Pinned", "LastMessageAt", "ConversationId" },
                descending: new[] { false, false, false, true, true, false });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_conversations_TenantId_UserId_Archived_Pinned_LastMessageAt~",
                schema: "openagent",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "Archived",
                schema: "openagent",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "Favorite",
                schema: "openagent",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "ManualTitle",
                schema: "openagent",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "Pinned",
                schema: "openagent",
                table: "conversations");
        }
    }
}
