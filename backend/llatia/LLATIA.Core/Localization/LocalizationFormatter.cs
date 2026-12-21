using System;
using System.Globalization;

namespace LLATIA.Core.Localization;

public interface ILocalizationFormatter
{
    CultureInfo Culture { get; }
    string Number(long value);
    string Number(decimal value, int decimals = 2);
    string Date(DateTimeOffset value);
    string DateTime(DateTimeOffset value);
    string Path(string value);
}

public sealed class LocalizationFormatter : ILocalizationFormatter
{
    private const char LeftToRightIsolate = '\u2066';
    private const char PopDirectionalIsolate = '\u2069';
    private readonly ILocalizationService _localization;

    public LocalizationFormatter(ILocalizationService localization)
    {
        _localization = localization ?? throw new ArgumentNullException(nameof(localization));
    }

    public CultureInfo Culture
    {
        get
        {
            try { return CultureInfo.GetCultureInfo(_localization.CurrentCulture.FormattingCulture); }
            catch { return CultureInfo.GetCultureInfo("en-US"); }
        }
    }

    public string Number(long value) => value.ToString("N0", Culture);

    public string Number(decimal value, int decimals = 2) =>
        value.ToString($"N{Math.Clamp(decimals, 0, 8)}", Culture);

    public string Date(DateTimeOffset value) => value.ToLocalTime().ToString("d", Culture);

    public string DateTime(DateTimeOffset value) => value.ToLocalTime().ToString("g", Culture);

    public string Path(string value)
    {
        value ??= string.Empty;
        return _localization.CurrentCulture.IsRightToLeft
            ? string.Concat(LeftToRightIsolate, value, PopDirectionalIsolate)
            : value;
    }
}
