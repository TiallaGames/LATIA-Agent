using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LLATIA.Agent.Git;
using LLATIA.Agent.Network;
using LLATIA.Agent.Review;
using LLATIA.Agent.Sandbox;
using LLATIA.Agent.Secrets;
using LLATIA.Agent.Recovery;

namespace LLATIA.Agent.GitHub;

public sealed class GitHubIntegrationService
{
    private static readonly Uri ApiRoot = new("https://api.github.com/");
    private static readonly Uri DeviceCodeEndpoint = new("https://github.com/login/device/code");
    private static readonly Uri DeviceTokenEndpoint = new("https://github.com/login/oauth/access_token");
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private const int MaximumAttempts = 3;
    private readonly GitHubIntegrationStore _store;
    private readonly ReviewWorkflowStore _reviewStore;
    private readonly Func<INetworkPolicyBroker?> _networkBroker;
    private readonly Func<CompositeSecretSource?> _secretSource;
    private readonly IGitHubExternalWriteApprovalGate? _approvalGate;
    private readonly IExecutionBroker _executionBroker;
    private readonly WorktreeManager _worktreeManager;
    private readonly IOperationLedger? _operationLedger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _writeGates = new(StringComparer.Ordinal);

    public GitHubIntegrationService(
        GitHubIntegrationStore store,
        ReviewWorkflowStore reviewStore,
        Func<INetworkPolicyBroker?> networkBroker,
        Func<CompositeSecretSource?> secretSource,
        IExecutionBroker executionBroker,
        WorktreeManager worktreeManager,
        IGitHubExternalWriteApprovalGate? approvalGate = null,
        IOperationLedger? operationLedger = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _reviewStore = reviewStore ?? throw new ArgumentNullException(nameof(reviewStore));
        _networkBroker = networkBroker ?? throw new ArgumentNullException(nameof(networkBroker));
        _secretSource = secretSource ?? throw new ArgumentNullException(nameof(secretSource));
        _executionBroker = executionBroker ?? throw new ArgumentNullException(nameof(executionBroker));
        _worktreeManager = worktreeManager ?? throw new ArgumentNullException(nameof(worktreeManager));
        _approvalGate = approvalGate;
        _operationLedger = operationLedger;
    }

    public Task<GitHubIntegrationSettings> LoadSettingsAsync(
        CancellationToken cancellationToken = default)
        => _store.LoadSettingsAsync(cancellationToken);

    public Task SaveSettingsAsync(
        GitHubIntegrationSettings settings,
        CancellationToken cancellationToken = default)
        => _store.SaveSettingsAsync(
            settings with { UpdatedUtc = DateTimeOffset.UtcNow },
            cancellationToken);

    public Task<IReadOnlyList<GitHubExternalWriteReceipt>> ListWriteReceiptsAsync(
        int maximum = 50,
        CancellationToken cancellationToken = default)
        => _store.ListReceiptsAsync(maximum, cancellationToken);

    public Task<GitHubReceiptLedgerHealth> InspectWriteReceiptLedgerAsync(
        CancellationToken cancellationToken = default)
        => _store.InspectReceiptLedgerAsync(cancellationToken);

    public async Task<string> CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        return await WithAuthorizedClientAsync(
            settings,
            async (client, token, ct) =>
            {
                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Get,
                    RepositoryUri(settings, string.Empty),
                    token,
                    body: null,
                    ct).ConfigureAwait(false);
                var fullName = GetString(document.RootElement, "full_name");
                var visibility = GetString(document.RootElement, "visibility");
                return $"Connected to {fullName} ({visibility}).";
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubIssue> ReadIssueAsync(
        long number,
        CancellationToken cancellationToken = default)
    {
        if (number <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(number));
        }
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        return await WithAuthorizedClientAsync(
            settings,
            async (client, token, ct) =>
            {
                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Get,
                    RepositoryUri(settings, $"issues/{number}"),
                    token,
                    null,
                    ct).ConfigureAwait(false);
                var root = document.RootElement;
                return new GitHubIssue(
                    GetInt64(root, "number"),
                    Bound(GetString(root, "title"), 500),
                    Bound(GetString(root, "state"), 40),
                    Bound(GetString(root, "body"), 100_000),
                    GetString(root, "html_url"),
                    GetNestedString(root, "user", "login"),
                    GetDate(root, "updated_at"));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubPullRequest> ReadPullRequestAsync(
        long number,
        CancellationToken cancellationToken = default)
    {
        if (number <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(number));
        }
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        return await WithAuthorizedClientAsync(
            settings,
            async (client, token, ct) =>
            {
                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Get,
                    RepositoryUri(settings, $"pulls/{number}"),
                    token,
                    null,
                    ct).ConfigureAwait(false);
                return ParsePullRequest(document.RootElement);
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GitHubReviewComment>> ReadReviewCommentsAsync(
        long pullRequestNumber,
        CancellationToken cancellationToken = default)
    {
        if (pullRequestNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pullRequestNumber));
        }
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        return await WithAuthorizedClientAsync(
            settings,
            async (client, token, ct) =>
            {
                var result = new List<GitHubReviewComment>();
                for (var page = 1; page <= 10; page++)
                {
                    using var document = await SendJsonAsync(
                        client,
                        HttpMethod.Get,
                        RepositoryUri(settings, $"pulls/{pullRequestNumber}/comments?per_page=100&page={page}"),
                        token,
                        null,
                        ct).ConfigureAwait(false);
                    var items = document.RootElement.EnumerateArray().ToArray();
                    result.AddRange(items.Select(item => new GitHubReviewComment(
                        GetInt64(item, "id"),
                        pullRequestNumber,
                        Bound(GetString(item, "path"), 1_000),
                        TryGetInt32(item, "line") ?? TryGetInt32(item, "original_line"),
                        Bound(GetString(item, "body"), 20_000),
                        GetNestedString(item, "user", "login"),
                        GetString(item, "html_url"),
                        GetDate(item, "created_at"))));
                    if (items.Length < 100)
                    {
                        return result;
                    }
                }
                throw new InvalidOperationException(
                    "Review comment pagination exceeded the safe 1,000-comment bound; no incomplete list was returned.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubDeviceFlow> BeginOAuthDeviceFlowAsync(
        CancellationToken cancellationToken = default)
    {
        var settings = await _store.LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (settings.AuthenticationMode != GitHubAuthenticationMode.OAuth
            || string.IsNullOrWhiteSpace(settings.OAuthClientId))
        {
            throw new InvalidOperationException("An OAuth client id is required for device authorization.");
        }

        using var factory = CreateNetworkFactory();
        using var client = CreateClient(factory);
        using var document = await SendFormJsonAsync(
            client,
            DeviceCodeEndpoint,
            new Dictionary<string, string>
            {
                ["client_id"] = settings.OAuthClientId,
                ["scope"] = "repo read:org",
            },
            cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        var expiresIn = TryGetInt32(root, "expires_in") ?? 900;
        return new GitHubDeviceFlow(
            GetRequiredString(root, "device_code"),
            GetRequiredString(root, "user_code"),
            new Uri(GetRequiredString(root, "verification_uri"), UriKind.Absolute),
            Math.Clamp(TryGetInt32(root, "interval") ?? 5, 5, 60),
            DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(expiresIn, 60, 1_800)));
    }

    public async Task<string> CompleteOAuthDeviceFlowAsync(
        GitHubDeviceFlow flow,
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (flow.ExpiresUtc <= DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException("The GitHub device authorization has expired.");
        }
        var settings = await _store.LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        await RequireExplicitApprovalAsync(
            GitHubExternalWriteCategory.ConnectOAuth,
            sessionId,
            "Connect GitHub OAuth and store the resulting token in Windows Credential Manager",
            "github-oauth",
            cancellationToken).ConfigureAwait(false);

        using var factory = CreateNetworkFactory();
        using var client = CreateClient(factory);
        while (DateTimeOffset.UtcNow < flow.ExpiresUtc)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var document = await SendFormJsonAsync(
                client,
                DeviceTokenEndpoint,
                new Dictionary<string, string>
                {
                    ["client_id"] = settings.OAuthClientId,
                    ["device_code"] = flow.DeviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                },
                cancellationToken,
                allowOAuthPending: true).ConfigureAwait(false);
            var root = document.RootElement;
            var accessToken = GetString(root, "access_token");
            if (accessToken.Length > 0)
            {
                var material = accessToken.ToCharArray();
                try
                {
                    var secretSource = RequireSecretSource();
                    _ = await secretSource.StoreAsync(
                        new SecretStoreRequest
                        {
                            Scope = ResolveCredentialScope(settings, "github-oauth"),
                            DisplayName = $"GitHub OAuth for {settings.Owner}/{settings.Repository}",
                        },
                        material,
                        cancellationToken).ConfigureAwait(false);
                    return "GitHub OAuth credential stored in Windows Credential Manager.";
                }
                finally
                {
                    Array.Clear(material);
                }
            }

            var error = GetString(root, "error");
            if (error is not ("authorization_pending" or "slow_down"))
            {
                throw new InvalidOperationException("GitHub OAuth device authorization was denied or failed.");
            }
            var delay = error == "slow_down" ? flow.IntervalSeconds + 5 : flow.IntervalSeconds;
            await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken).ConfigureAwait(false);
        }
        throw new TimeoutException("GitHub OAuth device authorization expired.");
    }

    public async Task<GitHubWriteResult> CreateBranchAsync(
        GitHubCreateBranchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateBranch(request.Branch);
        ValidateCommitSha(request.CommitSha);
        if (IsProtectedBranch(request.Branch))
        {
            throw new InvalidOperationException("Creating a conventional protected branch is unavailable from Review.");
        }
        var worktree = await VerifyWorktreeContextAsync(
            request.SessionId,
            request.ReviewContext,
            requireClean: true,
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(request.Branch, request.ReviewContext.Branch, StringComparison.Ordinal)
            || !string.Equals(request.Branch, worktree.Branch, StringComparison.Ordinal)
            || !string.Equals(request.CommitSha, request.ReviewContext.HeadCommit, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The remote branch request does not match the reviewed worktree HEAD.");
        }
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        var key = IdempotencyKey(
            GitHubExternalWriteCategory.CreateBranch,
            settings,
            request.Branch,
            request.CommitSha);
        return await ExecuteWriteAsync(
            settings,
            request.SessionId,
            GitHubExternalWriteCategory.CreateBranch,
            key,
            request.Branch,
            async (client, token, ct) =>
            {
                var existing = await TryReadBranchShaAsync(client, token, settings, request.Branch, ct)
                    .ConfigureAwait(false);
                if (existing is not null)
                {
                    if (!string.Equals(existing, request.CommitSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The remote branch already points to a different commit.");
                    }
                    return new RemoteWriteOutcome(request.Branch, null, "Remote branch already exists at the requested commit.");
                }

                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Post,
                    RepositoryUri(settings, "git/refs"),
                    token,
                    new JsonObject
                    {
                        ["ref"] = "refs/heads/" + request.Branch,
                        ["sha"] = request.CommitSha,
                    },
                    ct).ConfigureAwait(false);
                return new RemoteWriteOutcome(
                    GetNestedString(document.RootElement, "object", "sha"),
                    null,
                    "Remote branch created.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubWriteResult> CreatePullRequestAsync(
        GitHubCreatePullRequestRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateBranch(request.HeadBranch);
        ValidateBranch(request.BaseBranch);
        var worktree = await VerifyWorktreeContextAsync(
            request.SessionId,
            request.ReviewContext,
            requireClean: true,
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(request.HeadBranch, worktree.Branch, StringComparison.Ordinal)
            || !string.Equals(request.BaseBranch, worktree.Registration.BaseBranch, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The pull request head/base do not match the reviewed worktree checkpoint.");
        }
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        var title = BoundRequired(request.Title, 500, nameof(request.Title));
        var body = Bound(request.Body, 99_800);
        var key = IdempotencyKey(
            GitHubExternalWriteCategory.CreatePullRequest,
            settings,
            request.HeadBranch,
            request.BaseBranch,
            title,
            ReviewFingerprint.Compute([body]),
            request.Draft.ToString());
        var marker = $"<!-- llatia:{key} -->";
        var markedBody = body.Length == 0 ? marker : body + "\n\n" + marker;
        return await ExecuteWriteAsync(
            settings,
            request.SessionId,
            GitHubExternalWriteCategory.CreatePullRequest,
            key,
            $"{request.HeadBranch} → {request.BaseBranch}",
            async (client, token, ct) =>
            {
                var existing = await FindPullRequestMarkerAsync(
                    client,
                    token,
                    settings,
                    request.HeadBranch,
                    request.BaseBranch,
                    marker,
                    ct).ConfigureAwait(false);
                if (existing is not null)
                {
                    return new RemoteWriteOutcome(
                        existing.Number.ToString(),
                        existing.HtmlUrl,
                        $"Reused previously created PR #{existing.Number} ({existing.State}).");
                }

                var remoteHead = await TryReadBranchShaAsync(
                    client,
                    token,
                    settings,
                    request.HeadBranch,
                    ct).ConfigureAwait(false);
                if (!string.Equals(
                        remoteHead,
                        request.ReviewContext.HeadCommit,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "The remote PR head does not match the reviewed checkpoint; push the reviewed HEAD first.");
                }
                var remoteBase = await TryReadBranchShaAsync(
                    client,
                    token,
                    settings,
                    request.BaseBranch,
                    ct).ConfigureAwait(false);
                if (!string.Equals(
                        remoteBase,
                        request.ReviewContext.BaseCommit,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        "The remote PR base advanced after the reviewed worktree base; rebase and confirm a new checkpoint.");
                }

                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Post,
                    RepositoryUri(settings, "pulls"),
                    token,
                    new JsonObject
                    {
                        ["title"] = title,
                        ["body"] = markedBody,
                        ["head"] = request.HeadBranch,
                        ["base"] = request.BaseBranch,
                        ["draft"] = request.Draft,
                    },
                    ct).ConfigureAwait(false);
                var root = document.RootElement;
                var number = GetInt64(root, "number");
                return new RemoteWriteOutcome(
                    number.ToString(),
                    GetString(root, "html_url"),
                    $"Created PR #{number}.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubWriteResult> PushBranchAsync(
        GitHubPushBranchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateBranch(request.Branch);
        if (IsProtectedBranch(request.Branch))
        {
            throw new InvalidOperationException("Direct push to a protected branch is not available from Review.");
        }
        var status = await VerifyWorktreeContextAsync(
            request.SessionId,
            request.ReviewContext,
            requireClean: true,
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(status.Branch, request.Branch, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The push branch does not match the reviewed worktree branch.");
        }
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        var key = IdempotencyKey(
            GitHubExternalWriteCategory.PushBranch,
            settings,
            request.Branch,
            request.ReviewContext.HeadCommit);
        return await ExecuteWriteAsync(
            settings,
            request.SessionId,
            GitHubExternalWriteCategory.PushBranch,
            key,
            request.Branch,
            async (client, token, ct) =>
            {
                if (await IsRemoteBranchProtectedAsync(client, token, settings, request.Branch, ct)
                        .ConfigureAwait(false) == true)
                {
                    throw new InvalidOperationException("GitHub reports that this branch is protected; direct Review push is blocked.");
                }
                var remoteSha = await TryReadBranchShaAsync(client, token, settings, request.Branch, ct)
                    .ConfigureAwait(false);
                if (string.Equals(remoteSha, request.ReviewContext.HeadCommit, StringComparison.OrdinalIgnoreCase))
                {
                    return new RemoteWriteOutcome(
                        request.ReviewContext.HeadCommit,
                        null,
                        "Remote branch already points to the reviewed commit.");
                }

                await PublishReviewedCommitsAsync(client, token, settings, request, ct).ConfigureAwait(false);
                var verifiedSha = await TryReadBranchShaAsync(client, token, settings, request.Branch, ct)
                    .ConfigureAwait(false);
                if (!string.Equals(
                        verifiedSha,
                        request.ReviewContext.HeadCommit,
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Git push completed without the expected remote ref state.");
                }
                return new RemoteWriteOutcome(
                    verifiedSha!,
                    null,
                    "Pushed the reviewed commit to a non-protected branch.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubWriteResult> MergePullRequestAsync(
        GitHubMergePullRequestRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PullRequestNumber <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request.PullRequestNumber));
        }
        ValidateCommitSha(request.ExpectedHeadSha);
        var mergeMethod = request.MergeMethod.Trim().ToLowerInvariant();
        if (mergeMethod is not ("merge" or "squash" or "rebase"))
        {
            throw new ArgumentException("Merge method must be merge, squash, or rebase.", nameof(request));
        }
        _ = await VerifyWorktreeContextAsync(
            request.SessionId,
            request.ReviewContext,
            requireClean: true,
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(
                request.ExpectedHeadSha,
                request.ReviewContext.HeadCommit,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The PR head does not match the reviewed HEAD commit.");
        }

        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        var key = IdempotencyKey(
            GitHubExternalWriteCategory.MergePullRequest,
            settings,
            request.PullRequestNumber.ToString(),
            request.ExpectedHeadSha,
            mergeMethod);
        return await ExecuteWriteAsync(
            settings,
            request.SessionId,
            GitHubExternalWriteCategory.MergePullRequest,
            key,
            $"PR #{request.PullRequestNumber}",
            async (client, token, ct) =>
            {
                using (var current = await SendJsonAsync(
                           client,
                           HttpMethod.Get,
                           RepositoryUri(settings, $"pulls/{request.PullRequestNumber}"),
                           token,
                           null,
                           ct).ConfigureAwait(false))
                {
                    var root = current.RootElement;
                    if (TryGetBoolean(root, "merged") == true)
                    {
                        return new RemoteWriteOutcome(
                            GetString(root, "merge_commit_sha"),
                            GetString(root, "html_url"),
                            "Pull request was already merged.");
                    }
                    var remoteHead = GetNestedString(root, "head", "sha");
                    if (!string.Equals(remoteHead, request.ExpectedHeadSha, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The remote PR head changed after review checkpoint confirmation.");
                    }
                    var remoteBase = GetNestedString(root, "base", "sha");
                    if (!string.Equals(
                            remoteBase,
                            request.ReviewContext.BaseCommit,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            "The remote PR base changed after review checkpoint confirmation; rebase and review again.");
                    }
                    if (!string.Equals(GetString(root, "state"), "open", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The pull request is not open.");
                    }
                }

                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Put,
                    RepositoryUri(settings, $"pulls/{request.PullRequestNumber}/merge"),
                    token,
                    new JsonObject
                    {
                        ["sha"] = request.ExpectedHeadSha,
                        ["merge_method"] = mergeMethod,
                    },
                    ct).ConfigureAwait(false);
                if (TryGetBoolean(document.RootElement, "merged") != true)
                {
                    throw new InvalidOperationException("GitHub did not merge the pull request.");
                }
                return new RemoteWriteOutcome(
                    GetString(document.RootElement, "sha"),
                    null,
                    "Pull request merged after checkpoint and explicit approval.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHubWriteResult> ReplyReviewCommentAsync(
        GitHubReplyReviewRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PullRequestNumber <= 0 || request.CommentId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request));
        }
        _ = await VerifyWorktreeContextAsync(
            request.SessionId,
            request.ReviewContext,
            requireClean: true,
            cancellationToken).ConfigureAwait(false);
        var settings = await RequireSettingsAsync(cancellationToken).ConfigureAwait(false);
        var body = BoundRequired(request.Body, 60_000, nameof(request.Body));
        var key = IdempotencyKey(
            GitHubExternalWriteCategory.ReplyReviewComment,
            settings,
            request.PullRequestNumber.ToString(),
            request.CommentId.ToString(),
            ReviewFingerprint.Compute([body]));
        var marker = $"<!-- llatia:{key} -->";
        return await ExecuteWriteAsync(
            settings,
            request.SessionId,
            GitHubExternalWriteCategory.ReplyReviewComment,
            key,
            $"PR #{request.PullRequestNumber} comment {request.CommentId}",
            async (client, token, ct) =>
            {
                var existing = await FindReplyMarkerAsync(
                    client,
                    token,
                    settings,
                    request.PullRequestNumber,
                    marker,
                    ct).ConfigureAwait(false);
                if (existing is not null)
                {
                    return new RemoteWriteOutcome(existing.Value.Id.ToString(), existing.Value.Url, "Reused existing review reply.");
                }

                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Post,
                    RepositoryUri(
                        settings,
                        $"pulls/{request.PullRequestNumber}/comments/{request.CommentId}/replies"),
                    token,
                    new JsonObject { ["body"] = body + "\n\n" + marker },
                    ct).ConfigureAwait(false);
                var root = document.RootElement;
                return new RemoteWriteOutcome(
                    GetInt64(root, "id").ToString(),
                    GetString(root, "html_url"),
                    "Review reply posted.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    public static bool IsProtectedBranch(string branch)
        => branch.Equals("main", StringComparison.OrdinalIgnoreCase)
           || branch.Equals("master", StringComparison.OrdinalIgnoreCase)
           || branch.Equals("develop", StringComparison.OrdinalIgnoreCase)
           || branch.StartsWith("release/", StringComparison.OrdinalIgnoreCase)
           || branch.StartsWith("production/", StringComparison.OrdinalIgnoreCase);

    private async Task<GitHubWriteResult> ExecuteWriteAsync(
        GitHubIntegrationSettings settings,
        string sessionId,
        GitHubExternalWriteCategory category,
        string idempotencyKey,
        string target,
        Func<HttpClient, ReadOnlyMemory<char>, CancellationToken, Task<RemoteWriteOutcome>> operation,
        CancellationToken cancellationToken)
    {
        var gate = _writeGates.GetOrAdd(idempotencyKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ledgerHealth = await _store.InspectReceiptLedgerAsync(cancellationToken)
                .ConfigureAwait(false);
            if (ledgerHealth.State == GitHubReceiptLedgerState.ReconciliationRequired)
            {
                throw new GitHubReceiptLedgerException(ledgerHealth);
            }
            var existing = await _store.FindReceiptAsync(idempotencyKey, cancellationToken)
                .ConfigureAwait(false);
            if (existing is { Status: GitHubExternalWriteStatus.Succeeded })
            {
                return new GitHubWriteResult(true, true, "External write already completed; reused its receipt.", existing);
            }
            if (ledgerHealth.State == GitHubReceiptLedgerState.CapacityReached && existing is null)
            {
                throw new GitHubReceiptLedgerException(ledgerHealth);
            }

            OperationRecord? globalOperation = null;
            if (_operationLedger is not null)
            {
                globalOperation = await _operationLedger.PrepareAsync(new OperationPrepareRequest
                {
                    Kind = "github-" + category,
                    IdempotencyKey = "github:" + idempotencyKey,
                    SessionId = sessionId,
                    LegacyReceiptId = existing?.Id ?? idempotencyKey,
                    RetryPolicy = OperationRetryPolicy.ReconcileThenRetry,
                    SafetyRequirements = OperationSafetyRequirement.Approval
                                         | OperationSafetyRequirement.NetworkPolicy
                                         | OperationSafetyRequirement.Permission
                                         | OperationSafetyRequirement.IdempotentTarget
                                         | OperationSafetyRequirement.RemoteReconciliation,
                }, cancellationToken).ConfigureAwait(false);
                if (globalOperation.State != OperationState.Prepared)
                {
                    throw new InvalidOperationException(
                        "This GitHub write is already terminal or unresolved in the global ledger; automatic replay is blocked.");
                }
            }

            try
            {
                await RequireExplicitApprovalAsync(
                    category,
                    sessionId,
                    DescribeCategory(category),
                    $"{settings.Owner}/{settings.Repository} · {target}",
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (_operationLedger is not null && globalOperation is not null)
                {
                    _ = await _operationLedger.FailAsync(
                        globalOperation.Id,
                        "github-approval-" + exception.GetType().Name,
                        definitelyNotStarted: true,
                        CancellationToken.None).ConfigureAwait(false);
                }
                throw;
            }

            var now = DateTimeOffset.UtcNow;
            var pending = new GitHubExternalWriteReceipt
            {
                Id = existing?.Id ?? "ghr_" + Guid.NewGuid().ToString("N"),
                IdempotencyKey = idempotencyKey,
                Category = category,
                Owner = settings.Owner,
                Repository = settings.Repository,
                Target = Bound(target, 500),
                Status = GitHubExternalWriteStatus.Pending,
                Attempts = (existing?.Attempts ?? 0) + 1,
                CreatedUtc = existing?.CreatedUtc ?? now,
                UpdatedUtc = now,
            };
            _ = await _store.SaveReceiptAsync(pending, cancellationToken).ConfigureAwait(false);
            var globalReceiptCommitted = false;
            try
            {
                if (_operationLedger is not null && globalOperation is not null)
                {
                    globalOperation = await _operationLedger.MarkStartedAsync(
                        globalOperation.Id,
                        cancellationToken).ConfigureAwait(false);
                }
                RecoveryFaultInjector.Hit(RecoveryFaultInjector.GitHubBeforeWrite);
                var outcome = await WithAuthorizedClientAsync(settings, operation, cancellationToken)
                    .ConfigureAwait(false);
                RecoveryFaultInjector.Hit(RecoveryFaultInjector.GitHubAfterWrite);
                if (_operationLedger is not null && globalOperation is not null)
                {
                    globalOperation = await _operationLedger.MarkSideEffectCommittedAsync(
                        globalOperation.Id,
                        "github-receipt",
                        outcome.ResourceId,
                        CancellationToken.None).ConfigureAwait(false);
                    globalReceiptCommitted = true;
                }
                var succeeded = pending with
                {
                    Status = GitHubExternalWriteStatus.Succeeded,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    RemoteResourceId = Bound(outcome.ResourceId, 200),
                    RemoteUrl = Bound(outcome.Url ?? string.Empty, 2_000),
                    ErrorCode = null,
                };
                _ = await _store.SaveReceiptAsync(succeeded, cancellationToken).ConfigureAwait(false);
                if (_operationLedger is not null && globalOperation is not null)
                {
                    _ = await _operationLedger.CompleteAsync(
                        globalOperation.Id,
                        "github-finalized",
                        CancellationToken.None).ConfigureAwait(false);
                }
                return new GitHubWriteResult(true, false, outcome.Message, succeeded);
            }
            catch (OperationCanceledException)
            {
                if (globalReceiptCommitted) throw;
                await MarkGlobalUnknownBestEffortAsync(
                    globalOperation,
                    "github-cancelled").ConfigureAwait(false);
                _ = await _store.SaveReceiptAsync(
                    pending with
                    {
                        Status = GitHubExternalWriteStatus.Unknown,
                        UpdatedUtc = DateTimeOffset.UtcNow,
                        ErrorCode = "needs-reconciliation",
                    },
                    CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (GitHubApiException exception) when (
                exception.StatusCode != HttpStatusCode.TooManyRequests
                && (int)exception.StatusCode < 500)
            {
                if (globalReceiptCommitted) throw;
                await MarkGlobalUnknownBestEffortAsync(
                    globalOperation,
                    "github-http-" + (int)exception.StatusCode).ConfigureAwait(false);
                var failed = pending with
                {
                    Status = GitHubExternalWriteStatus.Failed,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    ErrorCode = "http-" + (int)exception.StatusCode,
                };
                _ = await _store.SaveReceiptAsync(failed, cancellationToken).ConfigureAwait(false);
                return new GitHubWriteResult(false, false, "GitHub rejected the write; retrying reuses the same receipt.", failed);
            }
            catch (Exception exception)
            {
                if (globalReceiptCommitted) throw;
                await MarkGlobalUnknownBestEffortAsync(
                    globalOperation,
                    "github-" + exception.GetType().Name).ConfigureAwait(false);
                var unknown = pending with
                {
                    Status = GitHubExternalWriteStatus.Unknown,
                    UpdatedUtc = DateTimeOffset.UtcNow,
                    ErrorCode = "needs-reconciliation-" + exception.GetType().Name,
                };
                _ = await _store.SaveReceiptAsync(unknown, cancellationToken).ConfigureAwait(false);
                return new GitHubWriteResult(
                    false,
                    false,
                    "GitHub write outcome is unknown. Retry will reconcile remote state before any replay.",
                    unknown);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task MarkGlobalUnknownBestEffortAsync(
        OperationRecord? operation,
        string code)
    {
        if (_operationLedger is null || operation is null)
        {
            return;
        }
        try
        {
            _ = await _operationLedger.MarkUnknownAsync(
                operation.Id,
                code,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private async Task RequireExplicitApprovalAsync(
        GitHubExternalWriteCategory category,
        string sessionId,
        string reason,
        string resource,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var approvalGate = _approvalGate
                          ?? throw new InvalidOperationException("External GitHub writes are disabled because approval is unavailable.");
        if (!await approvalGate.AuthorizeAsync(
                category,
                sessionId,
                reason,
                resource,
                cancellationToken).ConfigureAwait(false))
        {
            throw new UnauthorizedAccessException("GitHub external write was not approved.");
        }
    }

    private async Task RequireCheckpointAsync(
        ReviewCheckpointContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!await _reviewStore.HasValidCheckpointAsync(context, cancellationToken)
                .ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                "The worktree changed after its last review checkpoint. Confirm the current review before any remote branch or PR write.");
        }
    }

    private async Task<WorktreeStatusSnapshot> VerifyWorktreeContextAsync(
        string sessionId,
        ReviewCheckpointContext context,
        bool requireClean,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await RequireCheckpointAsync(context, cancellationToken).ConfigureAwait(false);
        var status = await _worktreeManager.InspectAsync(context.WorktreeId, cancellationToken)
            .ConfigureAwait(false)
                     ?? throw new InvalidOperationException("The reviewed worktree is unavailable.");
        if (!status.Registration.Managed
            || !string.Equals(status.Registration.OwnerSessionId, sessionId, StringComparison.Ordinal)
            || !string.Equals(
                Path.GetFullPath(status.Registration.WorktreePath),
                Path.GetFullPath(context.RepositoryRoot),
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(status.Branch, context.Branch, StringComparison.Ordinal)
            || !string.Equals(status.CurrentCommit, context.HeadCommit, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(
                status.Registration.BaseCommit,
                context.BaseCommit,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The active worktree no longer matches its review checkpoint.");
        }
        if (status.HasConflicts || requireClean && status.Dirty)
        {
            throw new InvalidOperationException("Push and merge require a clean, conflict-free reviewed worktree.");
        }
        return status;
    }

    private async Task PublishReviewedCommitsAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        GitHubPushBranchRequest request,
        CancellationToken cancellationToken)
    {
        using (var remoteBase = await SendJsonAsync(
                   client,
                   HttpMethod.Get,
                   RepositoryUri(settings, "git/commits/" + request.ReviewContext.BaseCommit),
                   token,
                   null,
                   cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(
                    GetString(remoteBase.RootElement, "sha"),
                    request.ReviewContext.BaseCommit,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("The reviewed base commit is not available on GitHub.");
            }
        }

        var root = request.ReviewContext.RepositoryRoot;
        var ancestry = await RunLocalGitTextAsync(
            root,
            ["merge-base", "--is-ancestor", request.ReviewContext.BaseCommit, request.ReviewContext.HeadCommit],
            16 * 1024,
            cancellationToken,
            allowNonZeroExit: true).ConfigureAwait(false);
        if (ancestry.ExitCode != 0)
        {
            throw new InvalidOperationException("The reviewed HEAD is not descended from its checkpoint base.");
        }
        var revisions = await RunLocalGitTextAsync(
            root,
            [
                "rev-list", "--reverse", "--topo-order",
                $"{request.ReviewContext.BaseCommit}..{request.ReviewContext.HeadCommit}",
            ],
            4 * 1024 * 1024,
            cancellationToken).ConfigureAwait(false);
        var commits = revisions.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var commitSha in commits)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateCommitSha(commitSha);
            var rawCommit = await RunLocalGitTextAsync(
                root,
                ["cat-file", "commit", commitSha],
                4 * 1024 * 1024,
                cancellationToken).ConfigureAwait(false);
            var commit = ParseLocalCommit(commitSha, rawCommit.Output);
            await UploadChangedBlobsAsync(
                client,
                token,
                settings,
                root,
                commit,
                cancellationToken).ConfigureAwait(false);
            await UploadTreeAsync(
                client,
                token,
                settings,
                root,
                commit,
                cancellationToken).ConfigureAwait(false);
            await UploadCommitAsync(client, token, settings, commit, cancellationToken).ConfigureAwait(false);
        }

        var currentRemote = await TryReadBranchShaAsync(
            client,
            token,
            settings,
            request.Branch,
            cancellationToken).ConfigureAwait(false);
        if (string.Equals(
                currentRemote,
                request.ReviewContext.HeadCommit,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (currentRemote is null)
        {
            using var created = await SendJsonAsync(
                client,
                HttpMethod.Post,
                RepositoryUri(settings, "git/refs"),
                token,
                new JsonObject
                {
                    ["ref"] = "refs/heads/" + request.Branch,
                    ["sha"] = request.ReviewContext.HeadCommit,
                },
                cancellationToken).ConfigureAwait(false);
            if (!string.Equals(
                    GetNestedString(created.RootElement, "object", "sha"),
                    request.ReviewContext.HeadCommit,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("GitHub did not create the expected reviewed branch ref.");
            }
            return;
        }

        using var updated = await SendJsonAsync(
            client,
            HttpMethod.Patch,
            RepositoryUri(settings, "git/refs/heads/" + EscapePath(request.Branch)),
            token,
            new JsonObject
            {
                ["sha"] = request.ReviewContext.HeadCommit,
                ["force"] = false,
            },
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(
                GetNestedString(updated.RootElement, "object", "sha"),
                request.ReviewContext.HeadCommit,
                StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("GitHub did not fast-forward the reviewed branch ref.");
        }
    }

    private async Task UploadChangedBlobsAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        string root,
        LocalGitCommit commit,
        CancellationToken cancellationToken)
    {
        var firstParent = commit.Parents.FirstOrDefault()
                          ?? throw new InvalidOperationException("Publishing a root commit is not supported by this review flow.");
        var rawDiff = await RunLocalGitTextAsync(
            root,
            ["diff-tree", "--no-commit-id", "--raw", "-r", "-z", firstParent, commit.Sha],
            32 * 1024 * 1024,
            cancellationToken).ConfigureAwait(false);
        var blobs = ParseChangedBlobShas(rawDiff.Output);
        foreach (var blobSha in blobs)
        {
            var content = await ReadLocalGitBlobAsync(root, blobSha, cancellationToken).ConfigureAwait(false);
            try
            {
                using var document = await SendJsonAsync(
                    client,
                    HttpMethod.Post,
                    RepositoryUri(settings, "git/blobs"),
                    token,
                    new JsonObject
                    {
                        ["content"] = Convert.ToBase64String(content),
                        ["encoding"] = "base64",
                    },
                    cancellationToken).ConfigureAwait(false);
                if (!string.Equals(GetString(document.RootElement, "sha"), blobSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("GitHub returned a different content-addressed blob id.");
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(content);
            }
        }
    }

    private async Task UploadTreeAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        string root,
        LocalGitCommit commit,
        CancellationToken cancellationToken)
    {
        var treeOutput = await RunLocalGitTextAsync(
            root,
            ["ls-tree", "-r", "-z", commit.Sha],
            64 * 1024 * 1024,
            cancellationToken).ConfigureAwait(false);
        var entries = ParseTreeEntries(treeOutput.Output);
        if (entries.Count > 50_000)
        {
            throw new InvalidOperationException("The reviewed tree exceeds the bounded GitHub publication limit.");
        }
        var tree = new JsonArray();
        foreach (var entry in entries)
        {
            tree.Add(new JsonObject
            {
                ["path"] = entry.Path,
                ["mode"] = entry.Mode,
                ["type"] = entry.Type,
                ["sha"] = entry.Sha,
            });
        }
        using var document = await SendJsonAsync(
            client,
            HttpMethod.Post,
            RepositoryUri(settings, "git/trees"),
            token,
            new JsonObject { ["tree"] = tree },
            cancellationToken).ConfigureAwait(false);
        if (TryGetBoolean(document.RootElement, "truncated") == true
            || !string.Equals(GetString(document.RootElement, "sha"), commit.TreeSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("GitHub could not reproduce the reviewed Git tree exactly.");
        }
    }

    private static async Task UploadCommitAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        LocalGitCommit commit,
        CancellationToken cancellationToken)
    {
        var parents = new JsonArray();
        foreach (var parent in commit.Parents)
        {
            parents.Add(parent);
        }
        using var document = await SendJsonAsync(
            client,
            HttpMethod.Post,
            RepositoryUri(settings, "git/commits"),
            token,
            new JsonObject
            {
                ["message"] = commit.Message,
                ["tree"] = commit.TreeSha,
                ["parents"] = parents,
                ["author"] = IdentityJson(commit.Author),
                ["committer"] = IdentityJson(commit.Committer),
            },
            cancellationToken).ConfigureAwait(false);
        if (!string.Equals(GetString(document.RootElement, "sha"), commit.Sha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "GitHub could not reproduce the exact reviewed commit id; the remote ref was not updated.");
        }
    }

    private async Task<LocalGitResult> RunLocalGitTextAsync(
        string root,
        IReadOnlyList<string> arguments,
        int maximumCharacters,
        CancellationToken cancellationToken,
        bool allowNonZeroExit = false)
    {
        var startInfo = CreateLocalGitStartInfo(root, arguments);
        await using var lease = _executionBroker.AcquireLease(
            root,
            DefaultExecutionBroker.ReadOnlyProfileId,
            TimeSpan.FromMinutes(2));
        await using var process = await _executionBroker.StartProcessAsync(
            startInfo,
            lease,
            new ExecutionProcessOptions
            {
                Timeout = TimeSpan.FromMinutes(1),
                MaxOutputBytes = checked((long)maximumCharacters * 4L + 128 * 1024),
            },
            cancellationToken).ConfigureAwait(false);
        process.StandardInput.Close();
        var outputTask = ReadBoundedProcessOutputAsync(
            process.StandardOutput,
            process,
            cancellationToken,
            maximumCharacters);
        var errorTask = ReadBoundedProcessOutputAsync(
            process.StandardError,
            process,
            cancellationToken,
            64 * 1024);
        var receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
        var output = await outputTask.ConfigureAwait(false);
        _ = await errorTask.ConfigureAwait(false);
        if (!allowNonZeroExit && receipt.ExitCode != 0)
        {
            throw new InvalidOperationException("A brokered local Git object read failed.");
        }
        return new LocalGitResult(receipt.ExitCode ?? -1, output);
    }

    private async Task<byte[]> ReadLocalGitBlobAsync(
        string root,
        string sha,
        CancellationToken cancellationToken)
    {
        var sizeResult = await RunLocalGitTextAsync(
            root,
            ["cat-file", "-s", sha],
            64 * 1024,
            cancellationToken).ConfigureAwait(false);
        if (!long.TryParse(sizeResult.Output.Trim(), out var size) || size is < 0 or > 16L * 1024 * 1024)
        {
            throw new InvalidOperationException("A changed Git blob exceeds the 16 MiB bounded publication limit.");
        }
        var startInfo = CreateLocalGitStartInfo(root, ["cat-file", "blob", sha]);
        await using var lease = _executionBroker.AcquireLease(
            root,
            DefaultExecutionBroker.ReadOnlyProfileId,
            TimeSpan.FromMinutes(2));
        await using var process = await _executionBroker.StartProcessAsync(
            startInfo,
            lease,
            new ExecutionProcessOptions
            {
                Timeout = TimeSpan.FromMinutes(1),
                MaxOutputBytes = size + 128 * 1024,
            },
            cancellationToken).ConfigureAwait(false);
        process.StandardInput.Close();
        var errorTask = ReadBoundedProcessOutputAsync(process.StandardError, process, cancellationToken, 64 * 1024);
        var content = new byte[checked((int)size)];
        var total = 0;
        while (total < content.Length)
        {
            var read = await process.StandardOutput.BaseStream.ReadAsync(
                content.AsMemory(total),
                cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            _ = process.AccountOutput(read);
            total += read;
        }
        var receipt = await process.CompleteAsync(cancellationToken).ConfigureAwait(false);
        _ = await errorTask.ConfigureAwait(false);
        if (receipt.ExitCode != 0 || total != content.Length)
        {
            CryptographicOperations.ZeroMemory(content);
            throw new InvalidOperationException("A local Git blob could not be read completely.");
        }
        return content;
    }

    private static ProcessStartInfo CreateLocalGitStartInfo(
        string root,
        IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-C");
        startInfo.ArgumentList.Add(root);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        startInfo.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        startInfo.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        startInfo.Environment["LANG"] = "C";
        startInfo.Environment["LC_ALL"] = "C";
        startInfo.Environment["NO_COLOR"] = "1";
        return startInfo;
    }

    private static IReadOnlySet<string> ParseChangedBlobShas(string output)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var index = 0; index + 1 < tokens.Length; index += 2)
        {
            var metadata = tokens[index].TrimStart(':').Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (metadata.Length < 5)
            {
                continue;
            }
            var newMode = metadata[1];
            var newSha = metadata[3];
            if (newMode is "100644" or "100755" or "120000"
                && newSha.Any(character => character != '0'))
            {
                result.Add(newSha);
            }
        }
        return result;
    }

    private static IReadOnlyList<LocalGitTreeEntry> ParseTreeEntries(string output)
    {
        var result = new List<LocalGitTreeEntry>();
        foreach (var token in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = token.IndexOf('\t');
            if (tab <= 0 || tab == token.Length - 1)
            {
                continue;
            }
            var metadata = token[..tab].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (metadata.Length != 3 || metadata[1] is not ("blob" or "commit"))
            {
                continue;
            }
            result.Add(new LocalGitTreeEntry(token[(tab + 1)..], metadata[0], metadata[1], metadata[2]));
        }
        return result;
    }

    private static LocalGitCommit ParseLocalCommit(string expectedSha, string raw)
    {
        var separator = raw.IndexOf("\n\n", StringComparison.Ordinal);
        if (separator < 0)
        {
            throw new InvalidOperationException("The local Git commit object is malformed.");
        }
        string? tree = null;
        LocalGitIdentity? author = null;
        LocalGitIdentity? committer = null;
        var parents = new List<string>();
        foreach (var line in raw[..separator].Split('\n'))
        {
            if (line.StartsWith(' '))
            {
                throw new InvalidOperationException("Signed or extended Git commit headers require external push handling.");
            }
            var space = line.IndexOf(' ');
            var key = space > 0 ? line[..space] : line;
            var value = space > 0 ? line[(space + 1)..] : string.Empty;
            switch (key)
            {
                case "tree":
                    tree = value;
                    break;
                case "parent":
                    parents.Add(value);
                    break;
                case "author":
                    author = ParseIdentity(value);
                    break;
                case "committer":
                    committer = ParseIdentity(value);
                    break;
                default:
                    throw new InvalidOperationException(
                        "Signed, encoded, or extended Git commits require external push handling.");
            }
        }
        return new LocalGitCommit(
            expectedSha,
            tree ?? throw new InvalidOperationException("Git commit tree is missing."),
            parents,
            author ?? throw new InvalidOperationException("Git commit author is missing."),
            committer ?? throw new InvalidOperationException("Git commit committer is missing."),
            raw[(separator + 2)..]);
    }

    private static LocalGitIdentity ParseIdentity(string value)
    {
        var open = value.LastIndexOf(" <", StringComparison.Ordinal);
        var close = value.LastIndexOf("> ", StringComparison.Ordinal);
        if (open <= 0 || close <= open)
        {
            throw new InvalidOperationException("Git commit identity is malformed.");
        }
        var tail = value[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tail.Length != 2 || !long.TryParse(tail[0], out var seconds))
        {
            throw new InvalidOperationException("Git commit timestamp is malformed.");
        }
        var zone = tail[1];
        if (zone.Length != 5
            || zone[0] is not ('+' or '-')
            || !int.TryParse(zone[1..3], out var hours)
            || !int.TryParse(zone[3..5], out var minutes))
        {
            throw new InvalidOperationException("Git commit timezone is malformed.");
        }
        var offset = new TimeSpan(hours, minutes, 0);
        if (zone[0] == '-')
        {
            offset = -offset;
        }
        var date = DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(offset)
            .ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);
        return new LocalGitIdentity(
            value[..open],
            value[(open + 2)..close],
            date);
    }

    private static JsonObject IdentityJson(LocalGitIdentity identity)
        => new()
        {
            ["name"] = identity.Name,
            ["email"] = identity.Email,
            ["date"] = identity.Date,
        };

    private static async Task<string> ReadBoundedProcessOutputAsync(
        StreamReader reader,
        BrokeredProcess process,
        CancellationToken cancellationToken,
        int maximum = 128 * 1024)
    {
        var output = new StringBuilder();
        var buffer = new char[8 * 1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            _ = process.AccountOutput(checked((long)read * 4L));
            if (output.Length < maximum)
            {
                output.Append(buffer, 0, Math.Min(read, maximum - output.Length));
            }
        }
        return output.ToString();
    }

    private sealed record LocalGitResult(int ExitCode, string Output);

    private sealed record LocalGitIdentity(string Name, string Email, string Date);

    private sealed record LocalGitCommit(
        string Sha,
        string TreeSha,
        IReadOnlyList<string> Parents,
        LocalGitIdentity Author,
        LocalGitIdentity Committer,
        string Message);

    private sealed record LocalGitTreeEntry(string Path, string Mode, string Type, string Sha);

    private async Task<GitHubIntegrationSettings> RequireSettingsAsync(CancellationToken cancellationToken)
    {
        var settings = await _store.LoadSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (!settings.IsConfigured)
        {
            throw new InvalidOperationException("GitHub integration is disabled or incomplete.");
        }
        return settings;
    }

    private async Task<T> WithAuthorizedClientAsync<T>(
        GitHubIntegrationSettings settings,
        Func<HttpClient, ReadOnlyMemory<char>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var factory = CreateNetworkFactory();
        using var client = CreateClient(factory);
        if (settings.AuthenticationMode == GitHubAuthenticationMode.GitHubApp)
        {
            return await WithGitHubAppTokenAsync(settings, client, operation, cancellationToken)
                .ConfigureAwait(false);
        }

        var source = RequireSecretSource();
        var scope = ResolveCredentialScope(settings, "github-oauth");
        var handle = await source.ResolveAsync(
            new SecretRequest
            {
                Scope = scope,
                CandidateNames = ["LLATIA_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"],
                ExternalReference = ExternalReference(settings.SecretReference),
            },
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("GitHub OAuth credential is unavailable.");
        await using var lease = await source.LeaseAsync(handle, cancellationToken).ConfigureAwait(false);
        return await lease.UseAsync(
            (material, ct) => new ValueTask<T>(operation(client, material, ct)),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> WithGitHubAppTokenAsync<T>(
        GitHubIntegrationSettings settings,
        HttpClient client,
        Func<HttpClient, ReadOnlyMemory<char>, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        var appId = settings.AppId
                    ?? throw new InvalidOperationException("GitHub App id is missing.");
        var installationId = settings.InstallationId
                             ?? throw new InvalidOperationException("GitHub App installation id is missing.");
        var source = RequireSecretSource();
        var handle = await source.ResolveAsync(
            new SecretRequest
            {
                Scope = ResolveCredentialScope(settings, "github-app-private-key"),
                CandidateNames = ["LLATIA_GITHUB_APP_PRIVATE_KEY", "GITHUB_APP_PRIVATE_KEY"],
                ExternalReference = ExternalReference(settings.SecretReference),
            },
            cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("GitHub App private key is unavailable.");
        await using var lease = await source.LeaseAsync(handle, cancellationToken).ConfigureAwait(false);
        return await lease.UseAsync(
            async (privateKey, ct) =>
            {
                var jwt = CreateAppJwt(appId, privateKey.Span).ToCharArray();
                try
                {
                    using var document = await SendJsonAsync(
                        client,
                        HttpMethod.Post,
                        new Uri(ApiRoot, $"app/installations/{installationId}/access_tokens"),
                        jwt,
                        new JsonObject(),
                        ct).ConfigureAwait(false);
                    var token = GetRequiredString(document.RootElement, "token").ToCharArray();
                    try
                    {
                        return await operation(client, token, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        Array.Clear(token);
                    }
                }
                finally
                {
                    Array.Clear(jwt);
                }
            },
            cancellationToken).ConfigureAwait(false);
    }

    private BrokeredHttpClientFactory CreateNetworkFactory()
        => new(_networkBroker()
               ?? throw new InvalidOperationException("Network Policy Broker is not initialized."));

    private static HttpClient CreateClient(IBrokeredHttpClientFactory factory)
    {
        var client = factory.CreateClient(new NetworkClientDescriptor
        {
            Purpose = NetworkPurpose.CodeHosting,
            ToolName = "github-review",
            ExecutionProfileId = "desktop-agent",
            DataClassification = NetworkDataClassification.Credential,
            MaximumRedirectHops = 2,
            MaximumUploadBytes = 32L * 1024 * 1024,
            MaximumDownloadBytes = 16L * 1024 * 1024,
            AcceptedMimeTypes = ["application/json", "application/vnd.github+json", "text/json", "text/plain"],
        });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LLATIA-Desktop/1.0");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    private static async Task<JsonDocument> SendJsonAsync(
        HttpClient client,
        HttpMethod method,
        Uri uri,
        ReadOnlyMemory<char> token,
        JsonNode? body,
        CancellationToken cancellationToken,
        bool allowOAuthPending = false)
    {
        for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
        {
            using var request = new HttpRequestMessage(method, uri);
            if (!token.IsEmpty)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.ToString());
            }
            if (body is not null)
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(RequestTimeout);
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token)
                    .ConfigureAwait(false);
                return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
            }
            if (allowOAuthPending && response.StatusCode == HttpStatusCode.BadRequest)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token)
                    .ConfigureAwait(false);
                return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token)
                    .ConfigureAwait(false);
            }
            if (attempt < MaximumAttempts
                && method is { } retryMethod
                && (retryMethod == HttpMethod.Get || retryMethod == HttpMethod.Head)
                && (response.StatusCode == HttpStatusCode.TooManyRequests
                    || (int)response.StatusCode >= 500))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken)
                    .ConfigureAwait(false);
                continue;
            }
            throw new GitHubApiException(response.StatusCode);
        }
        throw new GitHubApiException(HttpStatusCode.ServiceUnavailable);
    }

    private static async Task<JsonDocument> SendFormJsonAsync(
        HttpClient client,
        Uri uri,
        IReadOnlyDictionary<string, string> fields,
        CancellationToken cancellationToken,
        bool allowOAuthPending = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new FormUrlEncodedContent(fields),
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RequestTimeout);
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode
            && !(allowOAuthPending && response.StatusCode == HttpStatusCode.BadRequest))
        {
            throw new GitHubApiException(response.StatusCode);
        }
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token)
            .ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token)
            .ConfigureAwait(false);
    }

    private static async Task<string?> TryReadBranchShaAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        string branch,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await SendJsonAsync(
                client,
                HttpMethod.Get,
                RepositoryUri(settings, "git/ref/heads/" + EscapePath(branch)),
                token,
                null,
                cancellationToken).ConfigureAwait(false);
            return GetNestedString(document.RootElement, "object", "sha");
        }
        catch (GitHubApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static async Task<bool?> IsRemoteBranchProtectedAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        string branch,
        CancellationToken cancellationToken)
    {
        try
        {
            using var document = await SendJsonAsync(
                client,
                HttpMethod.Get,
                RepositoryUri(settings, "branches/" + EscapePath(branch)),
                token,
                null,
                cancellationToken).ConfigureAwait(false);
            return TryGetBoolean(document.RootElement, "protected") ?? false;
        }
        catch (GitHubApiException exception) when (exception.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static async Task<GitHubPullRequest?> FindPullRequestMarkerAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        string head,
        string @base,
        string marker,
        CancellationToken cancellationToken)
    {
        for (var page = 1; page <= 100; page++)
        {
            var query = $"pulls?state=all&head={Uri.EscapeDataString(settings.Owner + ":" + head)}"
                        + $"&base={Uri.EscapeDataString(@base)}&per_page=100&page={page}";
            using var document = await SendJsonAsync(
                client,
                HttpMethod.Get,
                RepositoryUri(settings, query),
                token,
                null,
                cancellationToken).ConfigureAwait(false);
            var items = document.RootElement.EnumerateArray().ToArray();
            foreach (var item in items)
            {
                if (GetString(item, "body").Contains(marker, StringComparison.Ordinal))
                {
                    return ParsePullRequest(item);
                }
            }
            if (items.Length < 100)
            {
                return null;
            }
        }
        throw new InvalidOperationException(
            "PR idempotency reconciliation exceeded its safe pagination bound; no new PR was created.");
    }

    private static async Task<(long Id, string Url)?> FindReplyMarkerAsync(
        HttpClient client,
        ReadOnlyMemory<char> token,
        GitHubIntegrationSettings settings,
        long pullRequestNumber,
        string marker,
        CancellationToken cancellationToken)
    {
        for (var page = 1; page <= 100; page++)
        {
            using var document = await SendJsonAsync(
                client,
                HttpMethod.Get,
                RepositoryUri(settings, $"pulls/{pullRequestNumber}/comments?per_page=100&page={page}"),
                token,
                null,
                cancellationToken).ConfigureAwait(false);
            var items = document.RootElement.EnumerateArray().ToArray();
            foreach (var item in items)
            {
                if (GetString(item, "body").Contains(marker, StringComparison.Ordinal))
                {
                    return (GetInt64(item, "id"), GetString(item, "html_url"));
                }
            }
            if (items.Length < 100)
            {
                return null;
            }
        }
        throw new InvalidOperationException(
            "Review reply reconciliation exceeded its safe pagination bound; no new reply was posted.");
    }

    private static GitHubPullRequest ParsePullRequest(JsonElement root)
        => new(
            GetInt64(root, "number"),
            Bound(GetString(root, "title"), 500),
            Bound(GetString(root, "state"), 40),
            Bound(GetString(root, "body"), 100_000),
            GetString(root, "html_url"),
            GetNestedString(root, "head", "ref"),
            GetNestedString(root, "base", "ref"),
            TryGetBoolean(root, "draft") ?? false,
            TryGetBoolean(root, "mergeable") ?? false,
            GetDate(root, "updated_at"));

    private CompositeSecretSource RequireSecretSource()
        => _secretSource()
           ?? throw new InvalidOperationException("Desktop Secret Source is not initialized.");

    private static string ResolveCredentialScope(
        GitHubIntegrationSettings settings,
        string fallback)
    {
        const string prefix = "credman://";
        if (!settings.SecretReference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }
        var scope = settings.SecretReference[prefix.Length..].Trim('/');
        if (scope.Length is 0 or > 100
            || scope.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))
        {
            throw new InvalidOperationException("The Credential Manager secret scope is invalid.");
        }
        return scope;
    }

    private static string? ExternalReference(string value)
        => value.StartsWith("op://", StringComparison.OrdinalIgnoreCase)
           || value.StartsWith("bw://", StringComparison.OrdinalIgnoreCase)
            ? value
            : null;

    private static Uri RepositoryUri(GitHubIntegrationSettings settings, string suffix)
    {
        var owner = Uri.EscapeDataString(settings.Owner);
        var repository = Uri.EscapeDataString(settings.Repository);
        var path = $"repos/{owner}/{repository}/" + suffix.TrimStart('/');
        return new Uri(ApiRoot, path);
    }

    private static string EscapePath(string value)
        => string.Join('/', value.Split('/').Select(Uri.EscapeDataString));

    private static string IdempotencyKey(
        GitHubExternalWriteCategory category,
        GitHubIntegrationSettings settings,
        params string[] components)
        => ReviewFingerprint.Compute(
            new[] { category.ToString(), settings.Owner, settings.Repository }.Concat(components));

    private static string CreateAppJwt(long appId, ReadOnlySpan<char> privateKey)
    {
        var now = DateTimeOffset.UtcNow;
        var header = Base64Url(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\"}"));
        var payload = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            iat = now.AddSeconds(-30).ToUnixTimeSeconds(),
            exp = now.AddMinutes(9).ToUnixTimeSeconds(),
            iss = appId,
        })));
        var unsigned = header + "." + payload;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKey);
        var signature = rsa.SignData(
            Encoding.ASCII.GetBytes(unsigned),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        return unsigned + "." + Base64Url(signature);
    }

    private static string Base64Url(byte[] value)
        => Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string DescribeCategory(GitHubExternalWriteCategory category)
        => category switch
        {
            GitHubExternalWriteCategory.ConnectOAuth => "Connect a GitHub OAuth account",
            GitHubExternalWriteCategory.CreateBranch => "Create a remote GitHub branch",
            GitHubExternalWriteCategory.PushBranch => "Push a reviewed non-protected branch",
            GitHubExternalWriteCategory.CreatePullRequest => "Create a GitHub pull request",
            GitHubExternalWriteCategory.ReplyReviewComment => "Reply to a GitHub review comment",
            GitHubExternalWriteCategory.MergePullRequest => "Merge a reviewed GitHub pull request",
            _ => "Write to GitHub",
        };

    private static void ValidateBranch(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length > 200
            || value.StartsWith("/", StringComparison.Ordinal)
            || value.EndsWith("/", StringComparison.Ordinal)
            || value.EndsWith(".", StringComparison.Ordinal)
            || value.Contains("..", StringComparison.Ordinal)
            || value.Any(character => char.IsWhiteSpace(character)
                                      || character is '~' or '^' or ':' or '?' or '*' or '[' or '\\'))
        {
            throw new ArgumentException("The Git branch name is invalid.", nameof(value));
        }
    }

    private static void ValidateCommitSha(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Length is < 7 or > 64 || value.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new ArgumentException("The Git commit id is invalid.", nameof(value));
        }
    }

    private static string BoundRequired(string value, int maximum, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        return Bound(value.Trim(), maximum);
    }

    private static string Bound(string? value, int maximum)
    {
        value ??= string.Empty;
        return value.Length <= maximum ? value : value[..maximum];
    }

    private static string GetRequiredString(JsonElement element, string property)
    {
        var value = GetString(element, property);
        return value.Length > 0
            ? value
            : throw new InvalidOperationException("GitHub response omitted a required field.");
    }

    private static string GetString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static string GetNestedString(JsonElement element, string parent, string property)
        => element.TryGetProperty(parent, out var nested) && nested.ValueKind == JsonValueKind.Object
            ? GetString(nested, property)
            : string.Empty;

    private static long GetInt64(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result)
            ? result
            : 0;

    private static int? TryGetInt32(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result)
            ? result
            : null;

    private static bool? TryGetBoolean(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static DateTimeOffset GetDate(JsonElement element, string property)
        => element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
           && value.TryGetDateTimeOffset(out var result)
            ? result
            : DateTimeOffset.MinValue;

    private sealed record RemoteWriteOutcome(string ResourceId, string? Url, string Message);

    private sealed class GitHubApiException : HttpRequestException
    {
        public GitHubApiException(HttpStatusCode statusCode)
            : base($"GitHub API request failed with status {(int)statusCode}.", null, statusCode)
        {
            StatusCode = statusCode;
        }

        public new HttpStatusCode StatusCode { get; }
    }
}
