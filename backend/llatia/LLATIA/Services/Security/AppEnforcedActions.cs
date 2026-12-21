using System.Collections.Generic;
using LLATIA.Core.Permissions;

namespace LLATIA.Services.Security
{
    public static class AppEnforcedActions
    {
        public static IReadOnlyList<EnforcedActionDescriptor> Build() => EnforcedActionCatalog.BuildDefault();
    }
}
