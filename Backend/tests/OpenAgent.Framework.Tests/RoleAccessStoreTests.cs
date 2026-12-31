using Microsoft.EntityFrameworkCore;
using OpenAgent.Contracts.Security;
using OpenAgent.Framework.Entities;
using OpenAgent.Framework.Security;
using Xunit;

namespace OpenAgent.Framework.Tests;

public sealed class RoleAccessStoreTests
{
    private const string ConnectionVariable = "OPENAGENT_TEST_ROLE_DATABASE";
    private const string Issuer = "https://identity.example";

    [RoleDatabaseFact]
    public async Task ChannelEmail_RequiresOneRealAccountAndCurrentAgentAccess()
    {
        await using RoleDatabase db = new("bootstrap");
        string tenant = db.NewTenant();
        Guid role = await db.CreateRoleAsync(tenant, "reader");
        SsoIdentity alice = new(Issuer, "a");
        Task<ChannelUser?> Resolve(string agent = "public") =>
            db.Store.ResolveAsync(tenant, Issuer, "alice@corp.test", agent, default);

        await db.Store.CreateInvitationAsync(tenant, "alice@corp.test", role);
        Assert.Null(await Resolve());
        Assert.Single(await db.ListPreAssignmentsAsync(tenant));
        await db.Store.RegisterUserAsync(tenant, alice, "alice@corp.test");
        Assert.Null(await Resolve());
        await db.Store.RegisterUserAsync(tenant, alice, "alice", " Alice@Corp.Test ");
        await db.Store.RegisterUserAsync(db.NewTenant(), new(Issuer, "other"), "other", "alice@corp.test");
        await db.Store.RegisterUserAsync(tenant, new("urn:openagent:basic", "test"), "test", "alice@corp.test");
        Assert.Null(await db.Store.ResolveAsync(tenant, "other", "alice@corp.test", "public", default));
        await db.RestrictAsync(tenant, "private", role);
        Assert.Equal(new ChannelUser(tenant, alice, "reader"), await Resolve("private"));
        var account = (await db.ListSignedInUsersAsync(tenant)).Single(item => item.Subject == "a");
        Assert.Equal(RoleAccessWriteResult.Saved,
            await db.Store.SetUserRoleAsync(tenant, account.Id, null, account.Revision));
        Assert.Null(await Resolve("private"));
        Assert.Equal(new ChannelUser(tenant, alice, null), await Resolve());
        await db.Store.RegisterUserAsync(tenant, new("another-issuer", "b"), "bob", "ALICE@corp.test");
        Assert.Null(await Resolve());
    }

    [RoleDatabaseFact]
    public async Task Login_ResolvesOneAccountAcrossTenants_AndNeverGuessesBetweenMatches()
    {
        await using RoleDatabase db = new("bootstrap");
        string tenant = db.NewTenant();
        Guid role = await db.CreateRoleAsync(tenant, "reader");
        SsoIdentity alice = new(Issuer, "a");

        Assert.Null(await db.Store.ResolveLoginAsync("alice", default));
        // A pending pre-assignment is not an account, and local Basic users are not SSO logins.
        await db.Store.CreateInvitationAsync(tenant, "bob", role);
        Assert.Null(await db.Store.ResolveLoginAsync("bob", default));
        await db.Store.RegisterUserAsync(tenant, new("urn:openagent:basic", "test"), "test");
        Assert.Null(await db.Store.ResolveLoginAsync("test", default));
        Assert.Null(await db.Store.ResolveLoginAsync("", default));

        // The login resolves the user's own tenant; surrounding whitespace and case are ignored.
        await db.Store.RegisterUserAsync(tenant, alice, " Alice ", "alice@corp.test");
        ChannelUser? resolved = await db.Store.ResolveLoginAsync(" ALICE ", default);
        Assert.Equal(tenant, resolved!.TenantId);
        Assert.Equal(alice, resolved.Identity);

        // The role is whatever the account currently holds, read fresh every time.
        var account = (await db.ListSignedInUsersAsync(tenant)).Single(item => item.Subject == "a");
        Assert.Equal(RoleAccessWriteResult.Saved, await db.Store.SetUserRoleAsync(tenant, account.Id, role, account.Revision));
        Assert.Equal(new ChannelUser(tenant, alice, "reader"), await db.Store.ResolveLoginAsync("alice", default));

        // The same login in a second tenant is ambiguous: never pick the more privileged match.
        await db.Store.RegisterUserAsync(db.NewTenant(), new(Issuer, "b"), "alice");
        Assert.Null(await db.Store.ResolveLoginAsync("alice", default));
    }

    [RoleDatabaseFact]
    public async Task ChannelEmail_LosingVerificationRevokesOnlyChannelAccessUntilReverified()
    {
        await using RoleDatabase db = new("bootstrap");
        string tenant = db.NewTenant();
        SsoIdentity user = new(Issuer, "staff");
        const string email = "staff@corp.test";
        Guid role = await db.CreateRoleAsync(tenant, "reader");
        await db.RestrictAsync(tenant, "private", role);
        await db.Store.CreateInvitationAsync(tenant, email, role);
        Task<ChannelUser?> Resolve(string address) =>
            db.Store.ResolveAsync(tenant, Issuer, address, "private", default);

        await db.Store.RegisterUserAsync(tenant, user, "staff", email);
        Assert.Equal(user, (await Resolve(email))?.Identity);
        await db.Store.RegisterUserAsync(tenant, user, "staff");
        Assert.Null(await Resolve(email));
        Assert.Null(await db.Store.ResolveAsync(tenant, Issuer, email, "public", default));
        var profile = Assert.Single(await db.ListSignedInUsersAsync(tenant));
        Assert.Equal(email, profile.Email);
        Assert.Equal(role, profile.RoleId);
        await db.Store.RegisterUserAsync(tenant, user, "staff");
        Assert.Equal(profile, Assert.Single(await db.ListSignedInUsersAsync(tenant)));

        await db.Store.RegisterUserAsync(tenant, user, "staff", email);
        Assert.Equal(user, (await Resolve(email))?.Identity);
        await db.Store.RegisterUserAsync(tenant, user, "staff", "new@corp.test");
        Assert.Null(await Resolve(email));
        Assert.Equal(user, (await Resolve("new@corp.test"))?.Identity);
    }

    [RoleDatabaseFact]
    public async Task ChannelEmail_ReassignedMailboxNeverInheritsThePreviousRole()
    {
        await using RoleDatabase db = new("bootstrap");
        string tenant = db.NewTenant();
        const string address = "shared@corp.test";
        Guid role = await db.CreateRoleAsync(tenant, "reader");
        await db.RestrictAsync(tenant, "private", role);
        await db.Store.CreateInvitationAsync(tenant, address, role);
        SsoIdentity original = new(Issuer, "original");
        SsoIdentity replacement = new(Issuer, "replacement");
        await db.Store.RegisterUserAsync(tenant, original, "first", address);
        await db.Store.RegisterUserAsync(tenant, original, "first");
        await db.Store.RegisterUserAsync(tenant, replacement, "second", address);
        Assert.Null(await db.Store.ResolveAsync(tenant, Issuer, address, "private", default));
        Assert.Equal(new ChannelUser(tenant, replacement, null),
            await db.Store.ResolveAsync(tenant, Issuer, address, "public", default));
    }

    [RoleDatabaseFact]
    public async Task DesignatedAdmin_RequiresExactUsernameAndCanHandOffWithoutRegrant()
    {
        await using RoleDatabase database = new("real");
        string tenant = database.NewTenant();
        SsoIdentity first = new(Issuer, "first");
        SsoIdentity owner = new(Issuer, "owner");
        Assert.False((await database.Store.RegisterUserAsync(tenant, first, "owner"))?.IsAdministrator == true);
        Assert.False((await database.Store.RegisterUserAsync(tenant, new("other", "real"), "Real"))?.IsAdministrator == true);
        Assert.True((await database.Store.RegisterUserAsync(tenant, owner, "real"))?.IsAdministrator == true);
        AccessRole admin = Assert.Single(await database.Store.ListRolesAsync(tenant));
        Assert.Equal("Admin", admin.Name);
        var users = await database.ListSignedInUsersAsync(tenant);
        var original = users.Single(user => user.Username == "real");
        var next = users.Single(user => user.Username == "owner");
        Assert.Equal(admin.Id, original.RoleId);
        Assert.Equal(admin, await database.Store.GetAssignedRoleAsync(tenant, owner));
        Assert.Null(await database.Store.GetAssignedRoleAsync(tenant, first));
        Assert.Null(await database.Store.GetAssignedRoleAsync(database.NewTenant(), owner));
        Assert.Equal(RoleAccessWriteResult.LastAdministrator,
            await database.Store.SetUserRoleAsync(tenant, original.Id, null, original.Revision));
        Assert.Equal(RoleAccessWriteResult.Saved,
            await database.Store.SetUserRoleAsync(tenant, next.Id, admin.Id, next.Revision));
        Assert.True((await database.Store.GetAssignedRoleAsync(tenant, first))?.IsAdministrator == true);
        Assert.Equal(RoleAccessWriteResult.Saved,
            await database.Store.SetUserRoleAsync(tenant, original.Id, null, original.Revision));
        Assert.False((await database.Store.RegisterUserAsync(tenant, owner, "real"))?.IsAdministrator == true);
        Assert.Equal("real", await database.Store.GetInitialAdministratorAsync(tenant, default));
    }

    [RoleDatabaseFact]
    public async Task ProfileName_LabelsFirstLoginWithoutGrantingAdminOrConsumingInvitations()
    {
        await using RoleDatabase database = new("owner");
        string tenant = database.NewTenant();
        SsoIdentity identity = new(Issuer, Guid.NewGuid().ToString());
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        await database.Store.CreateInvitationAsync(tenant, "owner", role);
        await database.Store.CreateInvitationAsync(tenant, identity.Subject, role);

        Assert.Null(await database.Store.RegisterUserAsync(tenant, identity, "", displayName: "owner"));

        var account = Assert.Single(await database.ListSignedInUsersAsync(tenant));
        Assert.Equal("owner", account.Username);
        Assert.Equal(identity.Subject, account.Subject);
        Assert.Null(account.RoleId);
        Assert.Equal(2, (await database.ListPreAssignmentsAsync(tenant)).Count);
    }

    [RoleDatabaseFact]
    public async Task Registration_RepairsSubjectLabelAndPreservesLoginOnSparseTokens()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        SsoIdentity identity = new(Issuer, Guid.NewGuid().ToString());
        await database.Store.RegisterUserAsync(tenant, identity, "");
        var original = Assert.Single(await database.ListSignedInUsersAsync(tenant));
        Assert.Equal(identity.Subject, original.Username);
        Assert.Equal(AccessRole.AdminId, original.RoleId);

        await database.Store.RegisterUserAsync(tenant, identity, "", displayName: "Alice Smith");
        Assert.Equal("Alice Smith", await database.Store.GetInitialAdministratorAsync(tenant, default));
        await database.Store.RegisterUserAsync(tenant, identity, "alice", displayName: "Alice Smith");
        await database.Store.RegisterUserAsync(tenant, identity, "", "alice@example.com", "Alice Smith");
        await database.Store.RegisterUserAsync(tenant, identity, "");

        // The last login preserves the displayed address but revokes its channel verification.
        Assert.Equal(original with { Username = "alice", Email = "alice@example.com", Revision = original.Revision + 4 },
            Assert.Single(await database.ListSignedInUsersAsync(tenant)));
    }

    [RoleDatabaseTheory]
    [InlineData("alice", "alice.new@corp.com", "alice@corp.com")]
    [InlineData("alice-new", "alice@corp.com", "alice")]
    public async Task ProfileChangeAfterLookup_RejectsStaleGrantAndDelete(string newLogin, string newEmail, string lookup)
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-owner"), "owner");
        SsoIdentity original = new(Issuer, "sub-a");
        SsoIdentity replacement = new(Issuer, "sub-b");
        await database.Store.RegisterUserAsync(tenant, original, "alice", "alice@corp.com");
        var candidate = Assert.Single(await database.Store.MatchUsersAsync(tenant, lookup));

        await database.Store.RegisterUserAsync(tenant, original, newLogin, newEmail);
        await database.Store.RegisterUserAsync(tenant, replacement, "alice", "alice@corp.com");
        var latest = Assert.Single(await database.Store.MatchUsersAsync(tenant, lookup));
        Assert.Equal(replacement.Subject, latest.Subject);
        Assert.Equal(RoleAccessWriteResult.Conflict,
            await database.Store.SetUserRoleAsync(tenant, candidate.Id, AccessRole.AdminId, candidate.Revision));
        Assert.Equal(RoleAccessWriteResult.Conflict,
            await database.Store.DeleteUserAsync(tenant, candidate.Id, candidate.Revision));
        Assert.Null(await database.Store.GetAssignedRoleAsync(tenant, original));
        Assert.Null(await database.Store.GetAssignedRoleAsync(tenant, replacement));
        await database.Store.RegisterUserAsync(tenant, original, newLogin, newEmail);
        Assert.Equal(candidate.Revision + 1,
            (await database.ListSignedInUsersAsync(tenant)).Single(user => user.Id == candidate.Id).Revision);
    }

    [RoleDatabaseFact]
    public async Task VerifiedEmailWithoutLogin_CanLabelAccountAndClaimEmailInvitation()
    {
        await using RoleDatabase database = new("alice@example.com");
        string tenant = database.NewTenant();
        SsoIdentity identity = new(Issuer, Guid.NewGuid().ToString());
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        await database.Store.CreateInvitationAsync(tenant, "alice@example.com", role);

        var assigned = await database.Store.RegisterUserAsync(tenant, identity, "", "alice@example.com");

        Assert.Equal(role, assigned?.Id);
        Assert.Equal("alice@example.com", Assert.Single(await database.ListSignedInUsersAsync(tenant)).Username);
        await database.Store.RegisterUserAsync(tenant, identity, "", "new@example.com");
        Assert.Equal("new@example.com", Assert.Single(await database.ListSignedInUsersAsync(tenant)).Username);
    }

    [RoleDatabaseFact]
    public async Task RegisterUserAsync_ConcurrentFirstLogins_AssignsOneAdministratorPerTenant()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        string otherTenant = database.NewTenant();
        SsoIdentity[] accounts = Enumerable.Range(0, 8).Select(index => new SsoIdentity(Issuer, $"user-{index}")).ToArray();

        AccessRole?[] results = await Task.WhenAll(accounts.Select(account =>
            database.Store.RegisterUserAsync(tenant, account, "same-name")));

        int winnerIndex = Assert.Single(Enumerable.Range(0, results.Length).Where(index => results[index]?.IsAdministrator == true));
        SsoIdentity winner = accounts[winnerIndex];
        Assert.True((await database.Store.GetAssignedRoleAsync(tenant, winner))?.IsAdministrator == true);
        Assert.False((await database.Store.GetAssignedRoleAsync(tenant, winner with { Issuer = "https://other.example" }))?.IsAdministrator == true);
        Assert.True((await database.Store.RegisterUserAsync(tenant, winner, "renamed"))?.IsAdministrator == true);
        Assert.False((await database.Store.GetAssignedRoleAsync(otherTenant, winner))?.IsAdministrator == true);

        SsoIdentity otherWinner = accounts[(winnerIndex + 1) % accounts.Length];
        Assert.True((await database.Store.RegisterUserAsync(otherTenant, otherWinner, "same-name"))?.IsAdministrator == true);
        Assert.False((await database.Store.GetAssignedRoleAsync(tenant, otherWinner))?.IsAdministrator == true);
    }

    [RoleDatabaseFact]
    public async Task CreateInvitationAsync_NewLogin_SavesOnePendingAssignmentPerLogin()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        string otherTenant = database.NewTenant();
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        Guid otherRole = await database.CreateRoleAsync(otherTenant, "finance");

        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.CreateInvitationAsync(tenant, "  Wangwu@Corp.com ", role));
        Assert.Equal(RoleAccessWriteResult.Conflict, await database.Store.CreateInvitationAsync(tenant, "wangwu@corp.com", role));
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.CreateInvitationAsync(otherTenant, "wangwu@corp.com", otherRole));
        Assert.Equal(RoleAccessWriteResult.InvalidRole, await database.Store.CreateInvitationAsync(tenant, "zhaoliu", otherRole));
        Assert.Equal(RoleAccessWriteResult.InvalidRole, await database.Store.CreateInvitationAsync(tenant, "zhaoliu", Guid.NewGuid()));

        RoleAccessWriteResult[] concurrent = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => database.Store.CreateInvitationAsync(tenant, "zhaoliu", role)));
        Assert.Single(concurrent.Where(result => result == RoleAccessWriteResult.Saved));

        UserRoleAssignment pending = Assert.Single(await database.ListPreAssignmentsAsync(tenant, login: "wangwu"));
        Assert.True(pending.Pending);
        Assert.Equal("Wangwu@Corp.com", pending.Username);
        Assert.Equal(role, pending.RoleId);
        Assert.Equal(0, pending.Revision);
        Assert.Null(pending.Issuer);
        Assert.Null(pending.Subject);
        Assert.Null(pending.Email);
        Assert.Equal("zhaoliu", Assert.Single(await database.ListPreAssignmentsAsync(tenant, login: "zhaoliu")).Username);
        Assert.Equal(2, (await database.ListPreAssignmentsAsync(tenant)).Count);
    }

    [RoleDatabaseFact]
    public async Task CreateInvitationAsync_LoginOfSignedInUser_ReturnsConflict()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        await database.Store.RegisterUserAsync(tenant, new SsoIdentity(Issuer, "sub-zhangsan"), "ZhangSan", "zhangsan@corp.com");

        Assert.Equal(RoleAccessWriteResult.Conflict, await database.Store.CreateInvitationAsync(tenant, "zhangsan", role));
        Assert.Equal(RoleAccessWriteResult.Conflict, await database.Store.CreateInvitationAsync(tenant, "ZHANGSAN@Corp.com", role));
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.CreateInvitationAsync(tenant, "zhangsan.wu", role));
    }

    [RoleDatabaseFact]
    public async Task MatchUsersAsync_ExactTenantCandidates_DoNotGrantAmbiguousNamesOrMatchPartialIds()
    {
        await using RoleDatabase database = new("owner");
        string tenant = database.NewTenant();
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        SsoIdentity alice = new(Issuer, "sub-a");
        await database.Store.RegisterUserAsync(tenant, alice, "Alice", "Alice+work@corp.com");
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-b"), "Alice2");
        await database.Store.RegisterUserAsync(database.NewTenant(), new(Issuer, "sub-c"), "alice", "alice+work@corp.com");

        var match = Assert.Single(await database.Store.MatchUsersAsync(tenant, "  ALICE  "));
        Assert.Equal(alice.Subject, match.Subject);
        Assert.Equal(match, Assert.Single(await database.Store.MatchUsersAsync(tenant, "alice+work@corp.COM")));
        Assert.Empty(await database.Store.MatchUsersAsync(tenant, "Ali"));
        Assert.Empty(await database.Store.MatchUsersAsync(tenant, "sub-a"));
        await database.Store.RegisterUserAsync(tenant, new("other", "sub-a"), "Alice", "alice+work@corp.com");
        Assert.Equal(2, (await database.Store.MatchUsersAsync(tenant, "alice")).Count);
        Assert.Equal(2, (await database.Store.MatchUsersAsync(tenant, "alice+work@corp.com")).Count);
        Assert.Equal(RoleAccessWriteResult.Conflict, await database.Store.CreateInvitationAsync(tenant, "alice", role));
        Assert.All(await database.ListSignedInUsersAsync(tenant), user => Assert.Null(user.RoleId));
        Assert.Empty(await database.ListPreAssignmentsAsync(tenant));
    }

    [RoleDatabaseFact]
    public async Task AdministratorPreAssignment_CanBeCreatedOrEdited_RequiresLoginOrVerifiedEmail()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-owner"), "owner");
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        Assert.Equal(RoleAccessWriteResult.Saved,
            await database.Store.CreateInvitationAsync(tenant, "alice@corp.com", AccessRole.AdminId));
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.CreateInvitationAsync(tenant, "bob", role));
        var bob = Assert.Single(await database.ListPreAssignmentsAsync(tenant, "bob"));
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.SetInvitationRoleAsync(tenant, bob.Id, AccessRole.AdminId));

        Assert.Null(await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-mimic"), "ALICE@corp.com"));
        Assert.Null(await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-display"), "", displayName: "bob"));
        var candidate = Assert.Single(await database.Store.MatchUsersAsync(tenant, "alice@corp.com"));
        Assert.Equal("sub-mimic", candidate.Subject);
        Assert.Null(candidate.Email);
        Assert.Null(candidate.RoleId);
        Assert.Equal(2, (await database.ListPreAssignmentsAsync(tenant)).Count);
        Assert.Equal(AccessRole.AdminId,
            (await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-alice"), "alice", "Alice@corp.com"))?.Id);
        Assert.Equal(AccessRole.AdminId,
            (await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-bob"), "Bob"))?.Id);
        Assert.Empty(await database.ListPreAssignmentsAsync(tenant));
        Assert.Equal(2, (await database.Store.MatchUsersAsync(tenant, "alice@corp.com")).Count);
    }

    [RoleDatabaseFact]
    public async Task DeleteUserAsync_ProtectsLastSignedInAdminAndRevision_AndAllowsHandoffWithoutRegrant()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        SsoIdentity owner = new(Issuer, "sub-owner");
        await database.Store.RegisterUserAsync(tenant, owner, "owner");
        UserRoleAssignment initial = Assert.Single(await database.ListSignedInUsersAsync(tenant));
        await database.Store.CreateInvitationAsync(tenant, "next", AccessRole.AdminId);
        Assert.Equal(RoleAccessWriteResult.LastAdministrator, await database.Store.DeleteUserAsync(tenant, initial.Id, initial.Revision));
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-next"), "next");
        Assert.Equal(RoleAccessWriteResult.NotFound,
            await database.Store.DeleteUserAsync(database.NewTenant(), initial.Id, initial.Revision));
        Assert.Equal(RoleAccessWriteResult.Conflict,
            await database.Store.DeleteUserAsync(tenant, initial.Id, initial.Revision + 1));
        Assert.Equal("owner", await database.Store.GetInitialAdministratorAsync(tenant, default));
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.DeleteUserAsync(tenant, initial.Id, initial.Revision));
        Assert.Null(await database.Store.GetInitialAdministratorAsync(tenant, default));
        Assert.Null(await database.Store.GetAssignedRoleAsync(tenant, owner));
        Assert.Equal("next", Assert.Single(await database.ListSignedInUsersAsync(tenant)).Username);
        Assert.Null(await database.Store.RegisterUserAsync(tenant, owner, "owner"));
        var rejoined = Assert.Single(await database.ListSignedInUsersAsync(tenant, "owner"));
        Assert.NotEqual(initial.Id, rejoined.Id);
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.DeleteUserAsync(tenant, rejoined.Id, rejoined.Revision));
    }

    [RoleDatabaseFact]
    public async Task DeleteUserAsync_SecondInvitationByVerifiedEmail_CannotRegrantAfterRemoval()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-owner"), "owner");
        Guid finance = await database.CreateRoleAsync(tenant, "finance");
        await database.Store.CreateInvitationAsync(tenant, "alice", finance);
        await database.Store.CreateInvitationAsync(tenant, "alice@corp.com", AccessRole.AdminId);
        SsoIdentity identity = new(Issuer, "sub-alice");
        Assert.Equal(finance, (await database.Store.RegisterUserAsync(tenant, identity, "alice", "alice@corp.com"))?.Id);
        var user = Assert.Single(await database.ListSignedInUsersAsync(tenant, "alice"));
        Assert.Empty(await database.ListPreAssignmentsAsync(tenant));
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.DeleteUserAsync(tenant, user.Id, user.Revision));
        Assert.Null(await database.Store.RegisterUserAsync(tenant, identity, "alice", "alice@corp.com"));
    }

    [RoleDatabaseFact]
    public async Task ConcurrentRegistrationAndInvitation_NeverLeavePendingAssignmentForRegisteredUser()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-owner"), "owner");
        var invite = database.Store.CreateInvitationAsync(tenant, "alice", AccessRole.AdminId);
        var register = database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-alice"), "alice");
        await Task.WhenAll(invite, register);
        Assert.Contains(await invite, new[] { RoleAccessWriteResult.Saved, RoleAccessWriteResult.Conflict });
        Assert.Equal(await invite == RoleAccessWriteResult.Saved, (await register)?.IsAdministrator == true);
        Assert.Empty(await database.ListPreAssignmentsAsync(tenant));
    }

    [RoleDatabaseFact]
    public async Task DeleteUserAsync_ConcurrentAdminRemovals_LeaveOneAdministrator()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-owner"), "owner");
        await database.Store.CreateInvitationAsync(tenant, "other", AccessRole.AdminId);
        await database.Store.RegisterUserAsync(tenant, new(Issuer, "sub-other"), "other");
        var users = await database.ListSignedInUsersAsync(tenant);
        var results = await Task.WhenAll(users.Select(user => database.Store.DeleteUserAsync(tenant, user.Id, user.Revision)));
        Assert.Contains(RoleAccessWriteResult.Saved, results);
        Assert.Contains(RoleAccessWriteResult.LastAdministrator, results);
        Assert.Equal(AccessRole.AdminId, Assert.Single(await database.ListSignedInUsersAsync(tenant)).RoleId);
    }

    [RoleDatabaseFact]
    public async Task RegisterUserAsync_LoginMatchesPreAssignment_BindsRoleAndConsumesIt()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        Guid role = await database.CreateRoleAsync(tenant, "engineering");
        SsoIdentity wangwu = new(Issuer, "sub-wangwu");
        await database.Store.RegisterUserAsync(tenant, new SsoIdentity(Issuer, "sub-zhangsan"), "zhangsan");
        await database.Store.CreateInvitationAsync(tenant, "wangwu", role);

        AccessRole? assigned = await database.Store.RegisterUserAsync(tenant, wangwu, "WangWu");

        Assert.Equal(role, assigned?.Id);
        UserRoleAssignment user = Assert.Single(await database.ListSignedInUsersAsync(tenant, "WangWu"));
        Assert.Equal(role, user.RoleId);
        Assert.Equal(Issuer, user.Issuer);
        Assert.Equal("sub-wangwu", user.Subject);
        Assert.Empty(await database.ListPreAssignmentsAsync(tenant));

        Assert.False((await database.Store.RegisterUserAsync(tenant, wangwu, "WangWu"))?.IsAdministrator == true);
        Assert.Equal(role, Assert.Single(await database.ListSignedInUsersAsync(tenant, "WangWu")).RoleId);
    }

    [RoleDatabaseTheory]
    [InlineData("LISI@Example.com", true)]
    [InlineData(null, false)]
    [InlineData("other@example.com", false)]
    public async Task RegisterUserAsync_EmailPreAssignment_AppliesOnlyToTheSameEmail(string? email, bool bound)
    {
        await using RoleDatabase database = new("designated-owner");
        string tenant = database.NewTenant();
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        await database.Store.CreateInvitationAsync(tenant, "lisi@example.com", role);

        await database.Store.RegisterUserAsync(tenant, new SsoIdentity(Issuer, "sub-lisi"), "lisi", email);

        UserRoleAssignment user = Assert.Single(await database.ListSignedInUsersAsync(tenant));
        Assert.Equal(bound ? role : (Guid?)null, user.RoleId);
        Assert.Equal(bound ? 1 : 0, user.Revision);
        Assert.Equal(email, user.Email);
        Assert.Equal(bound ? 0 : 1, (await database.ListPreAssignmentsAsync(tenant)).Count);
    }

    [RoleDatabaseFact]
    public async Task RegisterUserAsync_PreAssignmentOfAnotherLoginOrTenant_IsNotApplied()
    {
        await using RoleDatabase database = new("designated-owner");
        string tenant = database.NewTenant();
        string otherTenant = database.NewTenant();
        Guid role = await database.CreateRoleAsync(tenant, "finance");
        Guid otherRole = await database.CreateRoleAsync(otherTenant, "finance");
        await database.Store.CreateInvitationAsync(otherTenant, "lisi", otherRole);
        await database.Store.CreateInvitationAsync(tenant, "lisi@example.com", role);

        await database.Store.RegisterUserAsync(tenant, new SsoIdentity(Issuer, "sub-lisi"), "lisi");

        Assert.Null(Assert.Single(await database.ListSignedInUsersAsync(tenant)).RoleId);
        Assert.Equal("lisi@example.com", Assert.Single(await database.ListPreAssignmentsAsync(tenant)).Username);
        Assert.Equal("lisi", Assert.Single(await database.ListPreAssignmentsAsync(otherTenant)).Username);
    }

    [RoleDatabaseFact]
    public async Task RegisterUserAsync_ExplicitRole_NotReplacedByStalePreAssignment()
    {
        await using RoleDatabase database = new("designated-owner");
        string tenant = database.NewTenant();
        Guid assigned = await database.CreateRoleAsync(tenant, "assigned");
        Guid stale = await database.CreateRoleAsync(tenant, "stale");
        SsoIdentity lisi = new(Issuer, "sub-lisi");
        await database.Store.RegisterUserAsync(tenant, lisi, "lisi");
        UserRoleAssignment user = Assert.Single(await database.ListSignedInUsersAsync(tenant));
        Assert.Equal(RoleAccessWriteResult.Saved,
            await database.Store.SetUserRoleAsync(tenant, user.Id, assigned, user.Revision));
        await database.InsertPreAssignmentAsync(tenant, "lisi", stale);

        await database.Store.RegisterUserAsync(tenant, lisi, "lisi");

        Assert.Equal(assigned, Assert.Single(await database.ListSignedInUsersAsync(tenant)).RoleId);
    }

    [RoleDatabaseFact]
    public async Task RegisterUserAsync_ConcurrentFirstLoginsWithPreAssignment_BindItOnce()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        Guid role = await database.CreateRoleAsync(tenant, "engineering");
        SsoIdentity wangwu = new(Issuer, "sub-wangwu");
        await database.Store.RegisterUserAsync(tenant, new SsoIdentity(Issuer, "sub-zhangsan"), "zhangsan");
        await database.Store.CreateInvitationAsync(tenant, "wangwu", role);

        AccessRole?[] results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => database.Store.RegisterUserAsync(tenant, wangwu, "wangwu")));

        // zhangsan is already the administrator, so no sign-in of wangwu can win that role.
        Assert.All(results, assigned => Assert.Equal(role, assigned?.Id));
        UserRoleAssignment user = Assert.Single(await database.ListSignedInUsersAsync(tenant, "wangwu"));
        Assert.Equal(role, user.RoleId);
        Assert.Equal(1, user.Revision);
    }

    [RoleDatabaseFact]
    public async Task RegisterUserAsync_VerifiedEmail_IsStoredAndKeptWhenALaterTokenHasNone()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        SsoIdentity lisi = new(Issuer, "sub-lisi");

        await database.Store.RegisterUserAsync(tenant, lisi, "lisi", "lisi@corp.com");
        Assert.Equal("lisi@corp.com", Assert.Single(await database.ListSignedInUsersAsync(tenant)).Email);

        await database.Store.RegisterUserAsync(tenant, lisi, "lisi");
        Assert.Equal("lisi@corp.com", Assert.Single(await database.ListSignedInUsersAsync(tenant)).Email);

        await database.Store.RegisterUserAsync(tenant, lisi, "lisi", "lisi.wu@corp.com");
        Assert.Equal("lisi.wu@corp.com", Assert.Single(await database.ListSignedInUsersAsync(tenant)).Email);
    }

    [RoleDatabaseFact]
    public async Task ListUsersAsync_MergesPreAssignments_FiltersAndPages()
    {
        await using RoleDatabase database = await SeedUsersAsync();
        string tenant = database.Tenants[0];
        Guid finance = database.Roles[0];
        Guid engineering = database.Roles[1];

        UserRolePage first = await database.Store.ListUsersAsync(tenant, null, null, false, 0, 3);
        Assert.Equal(["alice", "bob", "carol"], first.Users.Select(user => user.Username));
        Assert.True(first.HasMore);
        UserRolePage second = await database.Store.ListUsersAsync(tenant, null, null, false, 3, 3);
        Assert.Equal(["dave", "erin"], second.Users.Select(user => user.Username));
        Assert.False(second.HasMore);

        Assert.Equal(["alice", "dave"], (await database.ListUsersAsync(tenant, roleId: finance)).Select(user => user.Username));
        Assert.Equal(["carol", "erin"], (await database.ListUsersAsync(tenant, roleId: engineering)).Select(user => user.Username));
        Assert.Equal(["bob"], (await database.ListUsersAsync(tenant, unassigned: true)).Select(user => user.Username));

        Assert.Equal(["alice"], (await database.ListUsersAsync(tenant, "alice@corp")).Select(user => user.Username));
        Assert.Equal(["bob"], (await database.ListUsersAsync(tenant, "sub-b")).Select(user => user.Username));
        Assert.Equal(["dave"], (await database.ListUsersAsync(tenant, " DAV ")).Select(user => user.Username));
        Assert.Equal(["carol"], (await database.ListUsersAsync(tenant, "sub-carol")).Select(user => user.Username));
        Assert.Empty(await database.ListUsersAsync(tenant, "%"));
        Assert.Empty(await database.ListUsersAsync(tenant, "_"));
    }

    [RoleDatabaseFact]
    public async Task SummarizeUsersAsync_CountsPreAssignmentsWithTheirRoles()
    {
        await using RoleDatabase database = await SeedUsersAsync();

        UserRoleSummary summary = await database.Store.SummarizeUsersAsync(database.Tenants[0]);

        Assert.Equal(5, summary.Total);
        Assert.Equal(1, summary.Unassigned);
        Assert.Equal(2, summary.Pending);
        Assert.Equal(
            new[] { new RoleMemberCount(database.Roles[0], 2), new RoleMemberCount(database.Roles[1], 2) }
                .OrderBy(count => count.RoleId),
            summary.Roles.OrderBy(count => count.RoleId));
    }

    [RoleDatabaseFact]
    public async Task SetInvitationRoleAsync_OwnInvitationAndRole_UpdatesRole()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        string otherTenant = database.NewTenant();
        Guid finance = await database.CreateRoleAsync(tenant, "finance");
        Guid engineering = await database.CreateRoleAsync(tenant, "engineering");
        Guid foreign = await database.CreateRoleAsync(otherTenant, "finance");
        await database.Store.CreateInvitationAsync(tenant, "wangwu", finance);
        Guid invitation = Assert.Single(await database.ListPreAssignmentsAsync(tenant)).Id;

        Assert.Equal(RoleAccessWriteResult.NotFound, await database.Store.SetInvitationRoleAsync(otherTenant, invitation, foreign));
        Assert.Equal(RoleAccessWriteResult.InvalidRole, await database.Store.SetInvitationRoleAsync(tenant, invitation, foreign));
        Assert.Equal(RoleAccessWriteResult.NotFound, await database.Store.SetInvitationRoleAsync(tenant, Guid.NewGuid(), finance));
        Assert.Equal(RoleAccessWriteResult.Saved, await database.Store.SetInvitationRoleAsync(tenant, invitation, engineering));
        Assert.Equal(engineering, Assert.Single(await database.ListPreAssignmentsAsync(tenant)).RoleId);

        Assert.False(await database.Store.DeleteInvitationAsync(otherTenant, invitation));
        Assert.True(await database.Store.DeleteInvitationAsync(tenant, invitation));
        Assert.False(await database.Store.DeleteInvitationAsync(tenant, invitation));
        Assert.Empty(await database.ListPreAssignmentsAsync(tenant));
    }

    // alice (finance), bob (none) and carol (engineering) have signed in; dave and erin are pre-assigned.
    private static async Task<RoleDatabase> SeedUsersAsync()
    {
        RoleDatabase database = new("designated-owner");
        try
        {
            string tenant = database.NewTenant();
            database.Roles.Add(await database.CreateRoleAsync(tenant, "finance"));
            database.Roles.Add(await database.CreateRoleAsync(tenant, "engineering"));
            (string Name, int Role)[] users = [("alice", 0), ("bob", -1), ("carol", 1)];
            foreach ((string name, int role) in users)
            {
                await database.Store.RegisterUserAsync(tenant, new SsoIdentity(Issuer, $"sub-{name}"), name, $"{name}@corp.com");
                if (role >= 0)
                {
                    UserRoleAssignment user = Assert.Single(await database.ListSignedInUsersAsync(tenant, name));
                    await database.Store.SetUserRoleAsync(tenant, user.Id, database.Roles[role], user.Revision);
                }
            }
            await database.Store.CreateInvitationAsync(tenant, "dave", database.Roles[0]);
            await database.Store.CreateInvitationAsync(tenant, "erin", database.Roles[1]);
            return database;
        }
        catch
        {
            // The caller never took ownership, so the seed data has to be removed here.
            await database.DisposeAsync();
            throw;
        }
    }

    private static string? SkipReason =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable))
            ? $"Set {ConnectionVariable} to a migrated PostgreSQL test database."
            : null;

    [RoleDatabaseFact]
    public async Task AgentAccess_RequiresMatchingRoleEvenForTenantAdministrator()
    {
        await using RoleDatabase database = new();
        string tenant = database.NewTenant();
        var admin = new SsoIdentity(Issuer, "admin");
        var member = new SsoIdentity(Issuer, "member");
        Assert.True((await database.Store.RegisterUserAsync(tenant, admin, "admin"))?.IsAdministrator == true);
        Guid role = await database.CreateRoleAsync(tenant, "reader");
        await database.InsertPreAssignmentAsync(tenant, "member", role);
        await database.Store.RegisterUserAsync(tenant, member, "member");
        await database.RestrictAsync(tenant, "private", role);

        string[] agents = ["public", "private"];
        Assert.Empty(await database.Store.FindDeniedAgentsAsync(tenant, member, agents));
        Assert.Equal(["private"], await database.Store.FindDeniedAgentsAsync(tenant, admin, agents));
        Assert.Equal(["private"], await database.Store.FindDeniedAgentsAsync(tenant, null, agents));
    }

    private sealed class RoleDatabaseFactAttribute : FactAttribute
    {
        public RoleDatabaseFactAttribute() => Skip = SkipReason;
    }

    private sealed class RoleDatabaseTheoryAttribute : TheoryAttribute
    {
        public RoleDatabaseTheoryAttribute() => Skip = SkipReason;
    }

    /// <summary>A store over the test database that removes every row of its tenants when disposed.</summary>
    private sealed class RoleDatabase : IAsyncDisposable
    {
        private readonly IDbContextFactory<OpenAgentDbContext> _contexts = new RoleContextFactory(
            new DbContextOptionsBuilder<OpenAgentDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable(ConnectionVariable) ?? string.Empty).Options);

        internal RoleAccessStore Store { get; }
        internal List<string> Tenants { get; } = [];
        internal List<Guid> Roles { get; } = [];

        internal RoleDatabase(string initialUsername = "")
        {
            Store = new RoleAccessStore(_contexts, initialUsername);
        }

        internal string NewTenant()
        {
            string tenant = $"role-test-{Guid.NewGuid():N}";
            Tenants.Add(tenant);
            return tenant;
        }

        internal async Task<Guid> CreateRoleAsync(string tenant, string name)
        {
            return (await Store.CreateRoleAsync(tenant, name))!.Id;
        }

        internal async Task<List<UserRoleAssignment>> ListUsersAsync(
            string tenant, string? search = null, Guid? roleId = null, bool unassigned = false) =>
            (await Store.ListUsersAsync(tenant, search?.Trim(), roleId, unassigned, 0, 100)).Users.ToList();

        internal async Task<List<UserRoleAssignment>> ListSignedInUsersAsync(string tenant, string? search = null) =>
            (await ListUsersAsync(tenant, search)).Where(user => !user.Pending).ToList();

        internal async Task<List<UserRoleAssignment>> ListPreAssignmentsAsync(string tenant, string? login = null) =>
            (await ListUsersAsync(tenant, login)).Where(user => user.Pending).ToList();

        internal async Task RestrictAsync(string tenant, string agentId, Guid roleId)
        {
            await using OpenAgentDbContext database = await _contexts.CreateDbContextAsync();
            database.AgentConfigurations.Add(new AgentConfigurationEntity
            {
                TenantId = tenant, AgentId = agentId, Name = agentId, UpdatedAt = DateTimeOffset.UtcNow
            });
            await database.SaveChangesAsync();
            Assert.Equal(RoleAccessWriteResult.Saved,
                await Store.SavePolicyAsync(tenant, new AgentRolePolicy(agentId, true, [roleId], 0)));
        }

        /// <summary>Writes a pre-assignment directly, standing in for one created concurrently with a sign-in.</summary>
        internal async Task InsertPreAssignmentAsync(string tenant, string login, Guid roleId)
        {
            await using OpenAgentDbContext database = await _contexts.CreateDbContextAsync();
            database.SsoUserInvitations.Add(new SsoUserInvitationEntity
            {
                TenantId = tenant, Id = Guid.NewGuid(), Login = login, NormalizedLogin = login.ToUpperInvariant(),
                RoleId = roleId, CreatedAt = DateTimeOffset.UtcNow
            });
            await database.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await using OpenAgentDbContext database = await _contexts.CreateDbContextAsync();
            string[] tenants = [.. Tenants];
            await database.AgentRolePermissions.Where(item => tenants.Contains(item.TenantId)).ExecuteDeleteAsync();
            await database.AgentRolePolicies.Where(item => tenants.Contains(item.TenantId)).ExecuteDeleteAsync();
            await database.AgentConfigurations.Where(item => tenants.Contains(item.TenantId)).ExecuteDeleteAsync();
            await database.RoleAccessAdministrators.Where(item => tenants.Contains(item.TenantId)).ExecuteDeleteAsync();
            await database.SsoUserInvitations.Where(item => tenants.Contains(item.TenantId)).ExecuteDeleteAsync();
            await database.SsoUserRoles.Where(item => tenants.Contains(item.TenantId)).ExecuteDeleteAsync();
            await database.AccessRoles.Where(item => tenants.Contains(item.TenantId)).ExecuteDeleteAsync();
        }
    }

    private sealed class RoleContextFactory(DbContextOptions<OpenAgentDbContext> options)
        : IDbContextFactory<OpenAgentDbContext>
    {
        public OpenAgentDbContext CreateDbContext() => new(options);
    }
}
