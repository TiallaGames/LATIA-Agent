
using System;
using System.Collections.Generic;
using LLATIA.Core.Events;

namespace LLATIA.Core.Localization
{
    public sealed record LocalizationCulture(
        string Code,
        string EnglishName,
        string NativeName,
        string FormattingCulture,
        bool IsRightToLeft = false,
        bool IsPseudo = false)
    {
        public static LocalizationCulture English { get; } =
            new("en", "English", "English", "en-US");
        public static LocalizationCulture SimplifiedChinese { get; } =
            new("zh-CN", "Simplified Chinese", "简体中文", "zh-CN");
        public static LocalizationCulture TraditionalChinese { get; } =
            new("zh-TW", "Traditional Chinese", "繁體中文", "zh-TW");
        public static LocalizationCulture Japanese { get; } =
            new("ja", "Japanese", "日本語", "ja-JP");
        public static LocalizationCulture Pseudo { get; } =
            new("qps-ploc", "Pseudo (expanded)", "Pseudo · expanded", "en-US", IsPseudo: true);
        public static LocalizationCulture PseudoMirrored { get; } =
            new("qps-plocm", "Pseudo (mirrored)", "Pseudo · RTL", "ar-SA", IsRightToLeft: true, IsPseudo: true);

        public static IReadOnlyList<LocalizationCulture> Supported { get; } =
            new[]
            {
                English,
                SimplifiedChinese,
                TraditionalChinese,
                Japanese,
                Pseudo,
                PseudoMirrored,
            };

        public static LocalizationCulture Resolve(string? code)
        {
            if (string.IsNullOrWhiteSpace(code) || code.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var os = System.Globalization.CultureInfo.CurrentUICulture;
                    if (os.Name.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)
                        || os.Name.StartsWith("zh-TW", StringComparison.OrdinalIgnoreCase)
                        || os.Name.StartsWith("zh-HK", StringComparison.OrdinalIgnoreCase)
                        || os.Name.StartsWith("zh-MO", StringComparison.OrdinalIgnoreCase))
                        return TraditionalChinese;
                    if (os.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return SimplifiedChinese;
                    if (os.Name.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return Japanese;
                }
                catch {                     }
                return English;
            }
            foreach (var c in Supported)
                if (string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase)) return c;
            if (code.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)) return TraditionalChinese;
            if (code.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return SimplifiedChinese;
            if (code.StartsWith("ja", StringComparison.OrdinalIgnoreCase)) return Japanese;
            return English;
        }
    }

    public readonly record struct LocalizationKey(string Value)
    {
        public string Group => Value.IndexOf('.') is var i and > 0 ? Value[..i] : "";
        public override string ToString() => Value;
        public static implicit operator LocalizationKey(string value) => new(value);
    }

    public sealed record LocalizationResource(LocalizationCulture Culture, IReadOnlyDictionary<string, string> Strings);

    public sealed record LocalizationFallbackPolicy
    {
        public bool FallBackToEnglish { get; init; } = true;

        public bool ShowBracketedKeyWhenMissing { get; init; } = true;

        public int MaxTrackedMissingKeys { get; init; } = 200;
    }

    public sealed record LocalizationChangeEvent(LocalizationCulture Previous, LocalizationCulture Current);

    public interface ILocalizationService
    {
        LocalizationCulture CurrentCulture { get; }
        LocalizationFallbackPolicy Fallback { get; }

        string Get(LocalizationKey key, string? englishDefault = null);

        string Format(LocalizationKey key, params object?[] arguments);

        string this[string key] { get; }

        void SetCulture(string? code);

        int MissingKeyCount { get; }

        event Action<LocalizationChangeEvent>? CultureChanged;
    }


    public sealed record LanguageChanged(string PreviousCode, string CurrentCode) : DomainEvent
    {
        public override string EventName => "localization.language-changed";
        public override string Summary => $"UI language changed: {PreviousCode} → {CurrentCode}";
    }

    public sealed record LocalizationResourceMissing(string Key, string CultureCode, int TotalMissing) : DomainEvent
    {
        public override string EventName => "localization.resource-missing";
        public override string Summary => $"Missing localization resource '{Key}' ({CultureCode}); {TotalMissing} distinct so far";
    }

    public sealed record AccessibilityPreferenceChanged(string Preference, string Value) : DomainEvent
    {
        public override string EventName => "accessibility.preference-changed";
        public override string Summary => $"Accessibility preference changed: {Preference} = {Value}";
    }
}
