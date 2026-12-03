using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OpenAgent.Framework.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentRoleAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "access_roles",
                schema: "openagent",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_access_roles", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "agent_role_policies",
                schema: "openagent",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(256)", nullable: false),
                    AgentId = table.Column<string>(type: "character varying(256)", nullable: false),
                    Restricted = table.Column<bool>(type: "boolean", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_role_policies", x => new { x.TenantId, x.AgentId });
                    table.ForeignKey(
                        name: "FK_agent_role_policies_agent_configurations_TenantId_AgentId",
                        columns: x => new { x.TenantId, x.AgentId },
                        principalSchema: "openagent",
                        principalTable: "agent_configurations",
                        principalColumns: new[] { "TenantId", "AgentId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "sso_user_roles",
                schema: "openagent",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Issuer = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    Subject = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Username = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    RoleId = table.Column<Guid>(type: "uuid", nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sso_user_roles", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_sso_user_roles_access_roles_TenantId_RoleId",
                        columns: x => new { x.TenantId, x.RoleId },
                        principalSchema: "openagent",
                        principalTable: "access_roles",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "agent_role_permissions",
                schema: "openagent",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "character varying(256)", nullable: false),
                    AgentId = table.Column<string>(type: "character varying(256)", nullable: false),
                    RoleId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_agent_role_permissions", x => new { x.TenantId, x.AgentId, x.RoleId });
                    table.ForeignKey(
                        name: "FK_agent_role_permissions_access_roles_TenantId_RoleId",
                        columns: x => new { x.TenantId, x.RoleId },
                        principalSchema: "openagent",
                        principalTable: "access_roles",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_agent_role_permissions_agent_role_policies_TenantId_AgentId",
                        columns: x => new { x.TenantId, x.AgentId },
                        principalSchema: "openagent",
                        principalTable: "agent_role_policies",
                        principalColumns: new[] { "TenantId", "AgentId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_access_roles_TenantId_NormalizedName",
                schema: "openagent",
                table: "access_roles",
                columns: new[] { "TenantId", "NormalizedName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_agent_role_permissions_TenantId_RoleId",
                schema: "openagent",
                table: "agent_role_permissions",
                columns: new[] { "TenantId", "RoleId" });

            migrationBuilder.CreateIndex(
                name: "IX_sso_user_roles_TenantId_Issuer_Subject",
                schema: "openagent",
                table: "sso_user_roles",
                columns: new[] { "TenantId", "Issuer", "Subject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sso_user_roles_TenantId_RoleId",
                schema: "openagent",
                table: "sso_user_roles",
                columns: new[] { "TenantId", "RoleId" });

            migrationBuilder.CreateIndex(
                name: "IX_sso_user_roles_TenantId_Username_Id",
                schema: "openagent",
                table: "sso_user_roles",
                columns: new[] { "TenantId", "Username", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_role_permissions",
                schema: "openagent");

            migrationBuilder.DropTable(
                name: "sso_user_roles",
                schema: "openagent");

            migrationBuilder.DropTable(
                name: "agent_role_policies",
                schema: "openagent");

            migrationBuilder.DropTable(
                name: "access_roles",
                schema: "openagent");
        }
    }
}
