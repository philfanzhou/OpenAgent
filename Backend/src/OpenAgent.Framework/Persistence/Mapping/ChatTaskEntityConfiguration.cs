using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Persistence.Mapping;

internal sealed class ChatTaskEntityConfiguration : IEntityTypeConfiguration<ChatTaskEntity>
{
    public void Configure(EntityTypeBuilder<ChatTaskEntity> entity)
    {
        entity.ToTable("chat_tasks");
        entity.HasKey(row => row.Cursor);
        entity.HasIndex(row => row.TurnId).IsUnique();
        entity.HasIndex(row => new { row.TenantId, row.UserId, row.Cursor });
        entity.HasIndex(row => new { row.TenantId, row.UserId, row.ConversationId, row.Cursor });
        entity.HasIndex(row => new { row.TenantId, row.UserId, row.State, row.Cursor });
        entity.HasIndex(row => row.EndedAt).HasFilter("\"EndedAt\" IS NULL");
    }
}
