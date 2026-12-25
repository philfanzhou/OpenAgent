using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace OpenAgent.Engine.Hosting.Authentication;

internal sealed class AgentAuthenticationOptionsValidator(IHostEnvironment? environment)
    : IValidateOptions<AgentAuthenticationOptions>
{
    public ValidateOptionsResult Validate(string? name, AgentAuthenticationOptions options)
    {
        if (options.Mode == AgentAuthenticationMode.Basic)
        {
            if (!string.IsNullOrWhiteSpace(options.BasicAdminPassword)
                && (options.BasicAdminPassword is "admin" or "test"
                    || options.BasicAdminPassword == options.BasicPassword))
            {
                return ValidateOptionsResult.Fail("BasicAdminPassword must differ from built-in and shared passwords.");
            }

            if (string.IsNullOrWhiteSpace(options.BasicTenantId))
            {
                return ValidateOptionsResult.Fail(
                    "Basic authentication requires a tenant ID.");
            }
        }

        if (options.Mode == AgentAuthenticationMode.JwtBearer)
        {
            return ValidateJwtBearerMode(options);
        }

        return ValidateOptionsResult.Success;
    }

    private ValidateOptionsResult ValidateJwtBearerMode(AgentAuthenticationOptions options)
    {
        if (!Uri.TryCreate(options.Authority, UriKind.Absolute, out Uri? authority))
        {
            return ValidateOptionsResult.Fail(
                "JWT Bearer Authority must be an absolute HTTP(S) URI.");
        }

        if (!string.IsNullOrWhiteSpace(options.MetadataAddress)
            && (!Uri.TryCreate(options.MetadataAddress, UriKind.Absolute, out Uri? metadataAddress)
                || (metadataAddress.Scheme != Uri.UriSchemeHttp
                    && metadataAddress.Scheme != Uri.UriSchemeHttps)))
        {
            return ValidateOptionsResult.Fail(
                "JWT Bearer MetadataAddress must be an absolute HTTP(S) URI.");
        }

        if (authority.Scheme != Uri.UriSchemeHttps && authority.Scheme != Uri.UriSchemeHttp)
        {
            return ValidateOptionsResult.Fail(
                "JWT Bearer Authority must be an absolute HTTP(S) URI.");
        }

        if (options.RequireHttpsMetadata && authority.Scheme != Uri.UriSchemeHttps)
        {
            return ValidateOptionsResult.Fail(
                "JWT Bearer Authority must use HTTPS when RequireHttpsMetadata is enabled.");
        }

        if (!options.RequireHttpsMetadata
            && authority.Scheme == Uri.UriSchemeHttp
            && authority.Host is not "localhost" and not "127.0.0.1")
        {
            return ValidateOptionsResult.Fail(
                "Insecure JWT metadata is permitted only for local Development endpoints.");
        }

        if (!options.RequireHttpsMetadata
            && environment != null
            && !environment.IsDevelopment())
        {
            return ValidateOptionsResult.Fail(
                "Production JWT metadata must require HTTPS.");
        }

        if (!string.IsNullOrWhiteSpace(options.MetadataAddress)
            && environment != null
            && !environment.IsDevelopment()
            && Uri.TryCreate(options.MetadataAddress, UriKind.Absolute, out Uri? metadataUri)
            && metadataUri.Scheme != Uri.UriSchemeHttps)
        {
            return ValidateOptionsResult.Fail(
                "Production JWT MetadataAddress must use HTTPS.");
        }

        return ValidateOptionsResult.Success;
    }
}
