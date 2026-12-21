namespace LLATIA.Core.Api;

public sealed record CompanionPairing(
    string ScopeId, string? Workspace, bool AllowEdits, bool UseConfiguredTaskModel = false, bool AllowTerminal = false);
