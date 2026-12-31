using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Persistence.Mapping;

internal sealed class AccountMemoryEntityConfiguration : IEntityTypeConfiguration<AccountMemoryEntity>
{
    public void Configure(EntityTypeBuilder<AccountMemoryEntity> entity)
    {
        entity.ToTable("account_memory");
        entity.HasKey(row => new { row.TenantId, row.UserId });
        entity.Property(row => row.TenantId).HasMaxLength(256);
        entity.Property(row => row.UserId).HasMaxLength(256);
        entity.Property(row => row.Note).HasMaxLength(2000);
    }
}
