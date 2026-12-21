using System.Threading;
using System.Threading.Tasks;
using LLATIA.Agent.GitHub;
using LLATIA.Core.Permissions;

namespace LLATIA.Services.Agent;

public sealed class GitHubExternalWriteApprovalGate : IGitHubExternalWriteApprovalGate
{
    private readonly IToolPermissionService? _permissions;

    public GitHubExternalWriteApprovalGate(IToolPermissionService? permissions)
    {
        _permissions = permissions;
    }

    public async ValueTask<bool> AuthorizeAsync(
        GitHubExternalWriteCategory category,
        string sessionId,
        string description,
        string redactedResource,
        CancellationToken cancellationToken = default)
    {
        if (_permissions is null)
        {
            return false;
        }
        var result = await _permissions.EvaluateAsync(
            ToolPermissionRequest.Create(
                ToolPermissionCategory.ConnectorAction,
                "github_" + category.ToString().ToLowerInvariant(),
                "Approve GitHub " + category,
                "github-repository",
                PermissionText.Clip(redactedResource, 180),
                ToolRiskLevel.Critical,
                description,
                sessionId: sessionId),
            cancellationToken).ConfigureAwait(false);
        return result.IsAllowed;
    }
}
