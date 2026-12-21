namespace LLATIA.Core.Ai;

public static class LocalModelDefaults
{
    public const int PresetVersion = 2;
    public const int LegacyContextLength = 4_096;
    public const int LegacyAgentUiContextLength = 8_192;
    public const int ContextLength = 32_768;
    public const int InputBudgetTokens = ContextLength / 2;
    public const int OutputBudgetTokens = ContextLength / 2;

    public static int UpgradeContextLength(int contextLength, int presetVersion)
    {
        if (contextLength <= 0
            || presetVersion < PresetVersion && contextLength is LegacyContextLength or LegacyAgentUiContextLength)
        {
            return ContextLength;
        }

        return Math.Max(contextLength, ContextLength);
    }
}
