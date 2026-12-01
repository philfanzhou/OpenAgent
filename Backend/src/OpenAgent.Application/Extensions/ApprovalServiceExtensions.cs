using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using OpenAgent.Application.Approvals;
using OpenAgent.Contracts.Approvals;

namespace OpenAgent.Application.Extensions;

internal static class ApprovalServiceExtensions
{
    internal static IServiceCollection AddApprovalServices(this IServiceCollection services)
    {
        // 持久化 IToolApprovalStore 由 Framework 注册；未注册时服务退化为进程内状态机。
        services.TryAddSingleton<IToolApprovalService, ToolApprovalService>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ToolApprovalSweeper>());
        return services;
    }
}
