using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSsoUserInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Email",
                schema: "openagent",
                table: "sso_user_roles",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "sso_user_invitations",
                schema: "openagent",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Login = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    NormalizedLogin = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RoleId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sso_user_invitations", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_sso_user_invitations_access_roles_TenantId_RoleId",
                        columns: x => new { x.TenantId, x.RoleId },
                        principalSchema: "openagent",
                        principalTable: "access_roles",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_sso_user_invitations_TenantId_NormalizedLogin",
                schema: "openagent",
                table: "sso_user_invitations",
                columns: new[] { "TenantId", "NormalizedLogin" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sso_user_invitations_TenantId_RoleId",
                schema: "openagent",
                table: "sso_user_invitations",
                columns: new[] { "TenantId", "RoleId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sso_user_invitations",
                schema: "openagent");

            migrationBuilder.DropColumn(
                name: "Email",
                schema: "openagent",
                table: "sso_user_roles");
        }
    }
}
