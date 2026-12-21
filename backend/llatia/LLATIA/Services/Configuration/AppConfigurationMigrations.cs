using System.Collections.Generic;
using LLATIA.Core.Configuration;

namespace LLATIA.Services.Configuration
{
    public static class AppConfigurationMigrations
    {
        public static IReadOnlyList<ConfigurationMigrationStep> All { get; } = new List<ConfigurationMigrationStep>
        {
            new(0, 1, "Adopt an unversioned settings file into schema v1 (stamp version; preserve all fields).",
                _ => {                                                  }),

            new(1, 2, "Enable the bounded local query planner and memory reranker by default.", obj =>
            {
                obj["QueryPlannerEnabled"] = true;
                obj["RerankerEnabled"] = true;
            }),
        };
    }
}
