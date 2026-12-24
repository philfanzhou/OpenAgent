using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddRoleAccessAdministrator : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "role_access_administrators",
                schema: "openagent",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    UserId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_role_access_administrators", x => x.TenantId);
                    table.ForeignKey(
                        name: "FK_role_access_administrators_sso_user_roles_TenantId_UserId",
                        columns: x => new { x.TenantId, x.UserId },
                        principalSchema: "openagent",
                        principalTable: "sso_user_roles",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_role_access_administrators_TenantId_UserId",
                schema: "openagent",
                table: "role_access_administrators",
                columns: new[] { "TenantId", "UserId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "role_access_administrators",
                schema: "openagent");
        }
    }
}
