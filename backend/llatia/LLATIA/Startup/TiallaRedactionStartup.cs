using Microsoft.Extensions.DependencyInjection;
using LLATIA.Core.Events;
using LLATIA.Core.Redaction;

namespace LLATIA.Startup
{
    public static class TiallaRedactionStartup
    {
        public static IServiceCollection AddTiallaRedaction(this IServiceCollection services)
        {
            services.AddSingleton<IRedactionService>(sp =>
                new RedactionService(policy: new RedactionPolicy(), bus: sp.GetService<IDomainEventBus>()));
            return services;
        }
    }
}
