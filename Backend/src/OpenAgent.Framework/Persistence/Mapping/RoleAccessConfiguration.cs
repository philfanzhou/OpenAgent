using Microsoft.EntityFrameworkCore;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Persistence.Mapping;

internal static class RoleAccessConfiguration
{
    internal static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AccessRoleEntity>(entity =>
        {
            entity.ToTable("access_roles");
            entity.HasKey(item => new { item.TenantId, item.Id });
            entity.HasIndex(item => new { item.TenantId, item.NormalizedName }).IsUnique();
            entity.Property(item => item.TenantId).HasMaxLength(256);
            entity.Property(item => item.Name).HasMaxLength(80);
            entity.Property(item => item.NormalizedName).HasMaxLength(80);
        });
        modelBuilder.Entity<SsoUserRoleEntity>(entity =>
        {
            entity.ToTable("sso_user_roles");
            entity.HasKey(item => new { item.TenantId, item.Id });
            entity.HasIndex(item => new { item.TenantId, item.Issuer, item.Subject }).IsUnique();
            entity.HasIndex(item => new { item.TenantId, item.Username, item.Id });
            entity.Property(item => item.TenantId).HasMaxLength(256);
            entity.Property(item => item.Issuer).HasMaxLength(512);
            entity.Property(item => item.Subject).HasMaxLength(255);
            entity.Property(item => item.Username).HasMaxLength(256);
            entity.Property(item => item.Email).HasMaxLength(256);
            entity.Property(item => item.ChannelEmailVerified).HasDefaultValue(false);
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.HasOne<AccessRoleEntity>().WithMany().HasForeignKey(item => new { item.TenantId, item.RoleId })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<SsoUserInvitationEntity>(entity =>
        {
            entity.ToTable("sso_user_invitations");
            entity.HasKey(item => new { item.TenantId, item.Id });
            entity.HasIndex(item => new { item.TenantId, item.NormalizedLogin }).IsUnique();
            entity.Property(item => item.TenantId).HasMaxLength(256);
            entity.Property(item => item.Login).HasMaxLength(256);
            entity.Property(item => item.NormalizedLogin).HasMaxLength(256);
            entity.HasOne<AccessRoleEntity>().WithMany().HasForeignKey(item => new { item.TenantId, item.RoleId })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<RoleAccessAdministratorEntity>(entity =>
        {
            entity.ToTable("role_access_administrators");
            entity.HasKey(item => item.TenantId);
            entity.Property(item => item.TenantId).HasMaxLength(256);
            entity.HasOne<SsoUserRoleEntity>().WithMany().HasForeignKey(item => new { item.TenantId, item.UserId })
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<AgentRolePolicyEntity>(entity =>
        {
            entity.ToTable("agent_role_policies");
            entity.HasKey(item => new { item.TenantId, item.AgentId });
            entity.Property(item => item.Revision).IsConcurrencyToken();
            entity.HasOne<AgentConfigurationEntity>().WithMany().HasForeignKey(item => new { item.TenantId, item.AgentId })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(item => item.Permissions).WithOne().HasForeignKey(item => new { item.TenantId, item.AgentId })
                .OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<AgentRolePermissionEntity>(entity =>
        {
            entity.ToTable("agent_role_permissions");
            entity.HasKey(item => new { item.TenantId, item.AgentId, item.RoleId });
            entity.HasOne<AccessRoleEntity>().WithMany().HasForeignKey(item => new { item.TenantId, item.RoleId })
                .OnDelete(DeleteBehavior.Restrict);
        });
    }
}
