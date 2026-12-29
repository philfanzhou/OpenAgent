using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OpenAgent.Framework.Configuration;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class MigrationModelTests
{
    [Theory]
    [InlineData("20261203021053_AddAgentRoleAccess", "AccessRoleEntity", "Id")]
    [InlineData("20261214053733_RecordFileShareRevocation", "ConversationEntity", "Archived")]
    [InlineData("20261214054306_ConversationBranchSource", "FileShareLinkEntity", "RevokedAt")]
    [InlineData("20261214054355_AddChatTasks", "ConversationEntity", "ConversationBranchJson")]
    [InlineData("20261229025110_VerifyChannelEmail", "ThirdPartyApiKeyEntity", "EncryptedKey")]
    [InlineData("20261229025110_VerifyChannelEmail", "SsoUserRoleEntity", "ChannelEmailVerified")]
    public void TargetModel_RetainsEarlierFields(string id, string entity, string field)
    {
        using var context = new OpenAgentDbContextFactory().CreateDbContext([]);
        var migrations = context.GetService<IMigrationsAssembly>();
        var migration = migrations.CreateMigration(migrations.Migrations[id], context.Database.ProviderName!);
        var model = migration.TargetModel.FindEntityType("OpenAgent.Framework.Entities." + entity);
        Assert.NotNull(model?.FindProperty(field));
    }
}
