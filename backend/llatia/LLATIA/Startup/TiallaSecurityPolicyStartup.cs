using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Security;
using LLATIA.Agent.Approvals;
using LLATIA.Agent.Config;
using LLATIA.Policy;
using LLATIA.Services;
using LLATIA.Services.Security;

namespace LLATIA.Startup
{
    public static class TiallaSecurityPolicyStartup
    {
        public static IServiceCollection AddTiallaSecurityPolicyCenter(this IServiceCollection services, AppSettings settings)
        {
            services.AddSingleton(_ => new SignedDesktopPolicyBundleStore(Path.Combine(
                AgentHome.Resolve().Directory,
                "policy")));
            services.AddSingleton(_ => new DesktopPolicyReceiptJournal(Path.Combine(
                AgentHome.Resolve().Directory,
                "audit")));
            services.AddSingleton<DesktopPolicyService>();
            services.AddSingleton<IDesktopPolicyService>(sp => sp.GetRequiredService<DesktopPolicyService>());
            services.AddSingleton<IDeclarativeApprovalPolicy>(sp => sp.GetRequiredService<DesktopPolicyService>());
            services.AddSingleton<ISecurityPolicyCenter>(sp =>
            {
                var policy = sp.GetRequiredService<IDesktopPolicyService>();
                var center = new SecurityPolicyCenter(
                    ruleProvider: () => AppSecurityPolicyRules.Build(settings, sp)
                        .Concat(policy.BuildSecurityRules())
                        .ToArray(),
                    bus: sp.GetService<IDomainEventBus>(),
                    correlation: sp.GetService<Core.Correlation.ICorrelationContextAccessor>());
                policy.Changed += center.Refresh;
                return center;
            });
            return services;
        }
    }
}
