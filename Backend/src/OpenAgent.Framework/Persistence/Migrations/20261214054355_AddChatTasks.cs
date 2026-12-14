using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddChatTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "chat_tasks",
                schema: "openagent",
                columns: table => new
                {
                    Cursor = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    ConversationId = table.Column<string>(type: "text", nullable: false),
                    TurnId = table.Column<string>(type: "text", nullable: false),
                    InstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "text", nullable: false),
                    AgentId = table.Column<string>(type: "text", nullable: true),
                    TraceId = table.Column<string>(type: "text", nullable: true),
                    State = table.Column<string>(type: "text", nullable: false),
                    ApprovalId = table.Column<string>(type: "text", nullable: true),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    LeaseUntil = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    StopRequested = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_tasks", x => x.Cursor);
                });

            migrationBuilder.CreateIndex(
                name: "IX_chat_tasks_InstanceId_EndedAt",
                schema: "openagent",
                table: "chat_tasks",
                columns: new[] { "InstanceId", "EndedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_tasks_TenantId_UserId_ConversationId_Cursor",
                schema: "openagent",
                table: "chat_tasks",
                columns: new[] { "TenantId", "UserId", "ConversationId", "Cursor" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_tasks_TenantId_UserId_Cursor",
                schema: "openagent",
                table: "chat_tasks",
                columns: new[] { "TenantId", "UserId", "Cursor" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_tasks_TenantId_UserId_State_Cursor",
                schema: "openagent",
                table: "chat_tasks",
                columns: new[] { "TenantId", "UserId", "State", "Cursor" });

            migrationBuilder.CreateIndex(
                name: "IX_chat_tasks_TurnId",
                schema: "openagent",
                table: "chat_tasks",
                column: "TurnId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "chat_tasks",
                schema: "openagent");
        }
    }
}
