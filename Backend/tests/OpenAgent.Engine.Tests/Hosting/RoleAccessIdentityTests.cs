using System.Security.Claims;
using OpenAgent.Engine.Host.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class RoleAccessIdentityTests
{
    [Fact]
    public void Read_UsesBearerIdentityOnlyAndEnforcesLengthAndNullBoundaries()
    {
        var nonBearer = new ClaimsIdentity(
            [new Claim("iss", "https://other-iss"), new Claim("sub", "other-sub")],
            "Basic");
        var bearer = new ClaimsIdentity(
        [
            new Claim("ISS", "https://issuer"),
            new Claim("SUB", new string('s', 255))
        ], "Bearer");
        var principal = new ClaimsPrincipal([nonBearer, bearer]);

        var sso = RoleAccessIdentity.Read(principal);
        Assert.NotNull(sso);
        Assert.Equal("https://issuer", sso.Issuer);
        Assert.Equal(new string('s', 255), sso.Subject);

        var tooLongSubject = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("iss", "https://issuer"), new Claim("sub", new string('s', 256))], "Bearer"));
        Assert.Null(RoleAccessIdentity.Read(tooLongSubject));

        var nullCharIssuer = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("iss", "https://iss\0bad"), new Claim("sub", "s")], "Bearer"));
        Assert.Null(RoleAccessIdentity.Read(nullCharIssuer));
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("TRUE", false)]
    [InlineData("false", false)]
    public void VerifiedEmail_OnlyAcceptsExplicitTrueFlags(string flag, bool expected)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("email", "user@example.com"),
            new Claim("email_verified", flag)
        ], "Bearer"));

        Assert.Equal(expected ? "user@example.com" : null, RoleAccessIdentity.VerifiedEmail(principal));
    }

    [Fact]
    public void VerifiedEmail_DuplicateEmailOrVerifiedClaims_ReturnsNull()
    {
        var duplicateEmail = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("email", "a@example.com"),
            new Claim("email", "b@example.com"),
            new Claim("email_verified", "true")
        ], "Bearer"));
        var duplicateVerified = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("email", "a@example.com"),
            new Claim("email_verified", "true"),
            new Claim("email_verified", "false")
        ], "Bearer"));

        Assert.Null(RoleAccessIdentity.VerifiedEmail(duplicateEmail));
        Assert.Null(RoleAccessIdentity.VerifiedEmail(duplicateVerified));
    }

    [Fact]
    public void Resolve_FallsBackToVerifiedBasicIdentity_WhenNoBearer()
    {
        var principal = new ClaimsPrincipal(
        [
            new ClaimsIdentity(
            [
                new Claim("sub", "basic-user"),
                new Claim("tenant_id", "t1"),
                new Claim("basic_verified", "true")
            ], "Basic")
        ]);

        var (sso, basic) = RoleAccessIdentity.Resolve(principal, "t1");
        Assert.Null(sso);
        Assert.NotNull(basic);
        Assert.Equal("basic-user", basic.Subject);
        Assert.Equal("urn:openagent:basic", basic.Issuer);

        var mismatched = RoleAccessIdentity.Resolve(principal, "other-tenant");
        Assert.Null(mismatched.Basic);
    }
}
