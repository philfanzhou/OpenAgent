using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RemoveAgentMaxTurns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaxTurns",
                schema: "openagent",
                table: "agent_configurations");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxTurns",
                schema: "openagent",
                table: "agent_configurations",
                type: "integer",
                nullable: false,
                defaultValue: 50);

            migrationBuilder.UpdateData(
                schema: "openagent",
                table: "agent_configurations",
                keyColumns: new[] { "AgentId", "TenantId" },
                keyValues: new object[] { "default", "development" },
                column: "MaxTurns",
                value: 50);

            migrationBuilder.UpdateData(
                schema: "openagent",
                table: "agent_configurations",
                keyColumns: new[] { "AgentId", "TenantId" },
                keyValues: new object[] { "intent-router", "development" },
                column: "MaxTurns",
                value: 5);
        }
    }
}
