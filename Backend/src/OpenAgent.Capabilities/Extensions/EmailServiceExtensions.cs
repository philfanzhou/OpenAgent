using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenAgent.Capabilities.Email;
using OpenAgent.Contracts.Capabilities;

namespace OpenAgent.Capabilities.Extensions;

internal static class EmailServiceExtensions
{
    internal static IServiceCollection AddEmailServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.SectionName));
        services.TryAddSingleton<IEmailSender, SmtpEmailSender>();
        services.TryAddEnumerable(ServiceDescriptor.Scoped<ICapabilitySource, EmailCapabilitySource>());
        return services;
    }
}
