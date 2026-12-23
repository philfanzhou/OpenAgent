using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Migrations
{
    /// <inheritdoc />
    public partial class ScopedAgentPartitions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PartitionId",
                schema: "openagent",
                table: "file_assets",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PartitionId",
                schema: "openagent",
                table: "conversations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_file_assets_TenantId_PartitionId_CreatedAt",
                schema: "openagent",
                table: "file_assets",
                columns: new[] { "TenantId", "PartitionId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_conversations_TenantId_PartitionId_LastMessageAt",
                schema: "openagent",
                table: "conversations",
                columns: new[] { "TenantId", "PartitionId", "LastMessageAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_file_assets_TenantId_PartitionId_CreatedAt",
                schema: "openagent",
                table: "file_assets");

            migrationBuilder.DropIndex(
                name: "IX_conversations_TenantId_PartitionId_LastMessageAt",
                schema: "openagent",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "PartitionId",
                schema: "openagent",
                table: "file_assets");

            migrationBuilder.DropColumn(
                name: "PartitionId",
                schema: "openagent",
                table: "conversations");
        }
    }
}
