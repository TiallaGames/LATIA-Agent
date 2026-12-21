
using System.Collections.Generic;

namespace LLATIA.Core.Permissions;

public sealed class ToolPermissionPolicy
{
    private readonly Dictionary<ToolPermissionCategory, ToolPermissionDecision> _defaults;

    public ToolPermissionProfile Profile { get; }

    public ToolPermissionPolicy(ToolPermissionProfile profile)
    {
        Profile = profile;
        _defaults = PresetFor(profile);
    }

    public ToolPermissionDecision DefaultFor(ToolPermissionCategory category)
        => _defaults.TryGetValue(category, out var d) ? d : ToolPermissionDecision.RequireApproval;

    public IReadOnlyDictionary<ToolPermissionCategory, ToolPermissionDecision> Defaults => _defaults;

    private const ToolPermissionDecision A = ToolPermissionDecision.Allow;
    private const ToolPermissionDecision D = ToolPermissionDecision.Deny;
    private const ToolPermissionDecision R = ToolPermissionDecision.RequireApproval;

    public static Dictionary<ToolPermissionCategory, ToolPermissionDecision> PresetFor(ToolPermissionProfile profile)
    {
        var map = profile switch
        {
            ToolPermissionProfile.ReadOnly => new Dictionary<ToolPermissionCategory, ToolPermissionDecision>
            {
                [ToolPermissionCategory.FileRead]       = A,
                [ToolPermissionCategory.FileWrite]      = D,
                [ToolPermissionCategory.Network]        = R,
                [ToolPermissionCategory.Process]        = D,
                [ToolPermissionCategory.UnityControl]   = R,
                [ToolPermissionCategory.LocalApi]       = A,
                [ToolPermissionCategory.Memory]         = R,
                [ToolPermissionCategory.Browser]        = D,
                [ToolPermissionCategory.ExternalScript] = D,
            },

            ToolPermissionProfile.WorkspaceWrite => new Dictionary<ToolPermissionCategory, ToolPermissionDecision>
            {
                [ToolPermissionCategory.FileRead]       = A,
                [ToolPermissionCategory.FileWrite]      = A,
                [ToolPermissionCategory.Network]        = A,
                [ToolPermissionCategory.Process]        = R,
                [ToolPermissionCategory.UnityControl]   = A,
                [ToolPermissionCategory.LocalApi]       = A,
                [ToolPermissionCategory.Memory]         = R,
                [ToolPermissionCategory.Browser]        = R,
                [ToolPermissionCategory.ExternalScript] = R,
            },

            ToolPermissionProfile.TrustedLocal => new Dictionary<ToolPermissionCategory, ToolPermissionDecision>
            {
                [ToolPermissionCategory.FileRead]       = A,
                [ToolPermissionCategory.FileWrite]      = A,
                [ToolPermissionCategory.Network]        = A,
                [ToolPermissionCategory.Process]        = A,
                [ToolPermissionCategory.UnityControl]   = A,
                [ToolPermissionCategory.LocalApi]       = A,
                [ToolPermissionCategory.Memory]         = A,
                [ToolPermissionCategory.Browser]        = R,
                [ToolPermissionCategory.ExternalScript] = R,
            },

            ToolPermissionProfile.SandboxAuto => new Dictionary<ToolPermissionCategory, ToolPermissionDecision>
            {
                [ToolPermissionCategory.FileRead]       = A,
                [ToolPermissionCategory.FileWrite]      = A,
                [ToolPermissionCategory.Network]        = A,
                [ToolPermissionCategory.Process]        = A,
                [ToolPermissionCategory.UnityControl]   = A,
                [ToolPermissionCategory.LocalApi]       = A,
                [ToolPermissionCategory.Memory]         = A,
                [ToolPermissionCategory.Browser]        = A,
                [ToolPermissionCategory.ExternalScript] = A,
            },

            _ => new Dictionary<ToolPermissionCategory, ToolPermissionDecision>
            {
                [ToolPermissionCategory.FileRead]       = A,
                [ToolPermissionCategory.FileWrite]      = R,
                [ToolPermissionCategory.Network]        = A,
                [ToolPermissionCategory.Process]        = R,
                [ToolPermissionCategory.UnityControl]   = R,
                [ToolPermissionCategory.LocalApi]       = A,
                [ToolPermissionCategory.Memory]         = R,
                [ToolPermissionCategory.Browser]        = R,
                [ToolPermissionCategory.ExternalScript] = R,
            },
        };

        map[ToolPermissionCategory.ConnectorRead] = profile switch
        {
            ToolPermissionProfile.TrustedLocal => A,
            ToolPermissionProfile.SandboxAuto => A,
            ToolPermissionProfile.ReadOnly => R,
            _ => R
        };
        map[ToolPermissionCategory.ConnectorAction] = profile switch
        {
            ToolPermissionProfile.TrustedLocal => A,
            ToolPermissionProfile.SandboxAuto => A,
            ToolPermissionProfile.ReadOnly => D,
            _ => R
        };

        map[ToolPermissionCategory.BrowserRead] = profile switch
        {
            ToolPermissionProfile.WorkspaceWrite => A,
            ToolPermissionProfile.TrustedLocal => A,
            ToolPermissionProfile.SandboxAuto => A,
            _ => R
        };
        map[ToolPermissionCategory.BrowserAction] = profile switch
        {
            ToolPermissionProfile.TrustedLocal => A,
            ToolPermissionProfile.SandboxAuto => A,
            ToolPermissionProfile.ReadOnly => D,
            _ => R
        };

        map[ToolPermissionCategory.SecretAccess] = D;
        map[ToolPermissionCategory.ComputerUse]  = R;
        map[ToolPermissionCategory.Unknown]      = R;
        return map;
    }
}
