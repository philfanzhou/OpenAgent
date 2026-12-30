using System.Security.Claims;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class RequestIdentityTests
{
    [Theory]
    [InlineData("sub", "expected-sub")]
    [InlineData("SUB", "expected-sub")]
    public void Subject_MatchesSubCaseInsensitively_BeforeNameIdentifier(string claimType, string expected)
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "name-id"),
            new Claim(claimType, "expected-sub")
        ], "Test"));

        Assert.Equal(expected, RequestIdentity.Subject(principal));
    }

    [Fact]
    public void Create_ApiKeyScheme_GroupsClaimsAndRoles()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
        [
            new Claim("sub", "u1"),
            new Claim("groups", "G1"),
            new Claim("group", "g1"),
            new Claim("Groups", "not-matched"),
            new Claim("group", "G2"),
            new Claim("custom", "a"),
            new Claim("Custom", "b"),
            new Claim("role", "Admin"),
            new Claim("roles", "admin"),
            new Claim("role", "Reader")
        ], "ApiKey"));

        AgentUserContext user = RequestIdentity.Create(principal, "t1", ["aud1"]);

        Assert.Equal(["G1", "G2"], user.Groups);
        Assert.Equal(["Admin", "Reader"], user.Roles);
        Assert.Equal("a,b", user.Claims["CUSTOM"]);
        Assert.Equal("g1,G2", user.Claims["group"]);
        Assert.Equal("G1,not-matched", user.Claims["groups"]);
        Assert.True(user.IsApiKey);
    }

    [Fact]
    public void Create_NonScopedScheme_FiltersClaimsAndOmitsTokenRolesAndGroups()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
        [
            new Claim("sub", "u1"),
            new Claim("groups", "g1"),
            new Claim("role", "Admin"),
            new Claim("custom", "secret"),
            new Claim("oa.direct_scope", "s1"),
            new Claim("preferred_username", "alice"),
            new Claim(ClaimTypes.Email, "a@b.c"),
            new Claim("email", "x@y.z")
        ], "Bearer"));

        AgentUserContext user = RequestIdentity.Create(principal, "t1", []);

        Assert.Empty(user.Roles);
        Assert.Empty(user.Groups);
        Assert.False(user.Claims.ContainsKey("sub"));
        Assert.False(user.Claims.ContainsKey("custom"));
        Assert.False(user.Claims.ContainsKey("groups"));
        Assert.Equal("s1", user.Claims["oa.direct_scope"]);
        Assert.Equal("alice", user.Claims["preferred_username"]);
        Assert.Equal("a@b.c", user.Claims[ClaimTypes.Email]);
        Assert.Equal("x@y.z", user.Claims["email"]);
    }

    [Fact]
    public void Create_DelegatedScheme_ReadsRolesButNotGroups()
    {
        ClaimsPrincipal principal = new(new ClaimsIdentity(
        [
            new Claim("sub", "u1"),
            new Claim("groups", "g1"),
            new Claim("custom", "kept"),
            new Claim("role", "reader")
        ], "delegated"));

        AgentUserContext user = RequestIdentity.Create(principal, "t1", []);

        Assert.Equal(["reader"], user.Roles);
        Assert.Empty(user.Groups);
        Assert.Equal("kept", user.Claims["custom"]);
        Assert.False(user.IsApiKey);
    }
}
