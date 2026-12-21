using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Permissions;
using LLATIA.Services;
using LLATIA.Services.Security;

namespace LLATIA.Startup
{
    public static class TiallaEnforcementStartup
    {
        public static IServiceCollection AddTiallaEnforcement(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton<IEnforcementCoverageRegistry>(_ =>
            {
                var registry = new EnforcementCoverageRegistry();
                registry.RegisterRange(AppEnforcedActions.Build());
                return registry;
            });

            services.AddSingleton<IExecutionBoundaryGuard>(sp => new ExecutionBoundaryGuard(
                sp.GetRequiredService<IEnforcementCoverageRegistry>(),
                sp.GetService<IToolPermissionService>(),
                sp.GetService<Core.Security.ISecurityPolicyCenter>(),
                sp.GetService<Core.Checkpoints.ICheckpointService>(),
                sp.GetService<IDomainEventBus>()));

            return services;
        }
    }
}
