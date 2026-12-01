using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Persistence.Mapping;

internal sealed class ToolApprovalEntityConfiguration : IEntityTypeConfiguration<ToolApprovalEntity>
{
    public void Configure(EntityTypeBuilder<ToolApprovalEntity> entity)
    {
        entity.ToTable("tool_approvals");
        entity.HasKey(item => item.ApprovalId);
        entity.Property(item => item.ApprovalId).HasMaxLength(64);
        entity.Property(item => item.TenantId).HasMaxLength(256);
        entity.Property(item => item.UserId).HasMaxLength(256);
        entity.Property(item => item.ConversationId).HasMaxLength(64);
        entity.Property(item => item.TurnId).HasMaxLength(256);
        entity.Property(item => item.ToolName).HasMaxLength(256);
        entity.Property(item => item.CallId).HasMaxLength(64);
        // 预览 JSON 落 jsonb；大小上限与工具结果预算同量级，防御性截断由能力域保证。
        entity.Property(item => item.PreviewJson).HasColumnType("jsonb");
        entity.Property(item => item.DecidedBy).HasMaxLength(256);
        entity.Property(item => item.ExecutionError).HasMaxLength(2048);
        entity.HasIndex(item => new { item.TenantId, item.ConversationId });
        entity.HasIndex(item => new { item.TenantId, item.State });
    }
}
