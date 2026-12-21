using SharedSecretRedactor = LLATIA.Trust.SecretRedactor;

namespace LLATIA.Core.Agents;

public static class SecretRedactor
{
    public static string Redact(string? text) => SharedSecretRedactor.Redact(text);

    public static string Redact(
        string? text,
        out bool rejectedSensitive,
        List<string>? categoriesFound) =>
        SharedSecretRedactor.Redact(text, out rejectedSensitive, categoriesFound);

    public static bool ContainsRejectGradeContent(string? text) =>
        SharedSecretRedactor.ContainsRejectGradeContent(text);
}
