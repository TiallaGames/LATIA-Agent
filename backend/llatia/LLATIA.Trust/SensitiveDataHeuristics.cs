
using System.Text.RegularExpressions;

namespace LLATIA.Trust;

[Flags]
public enum SensitiveDataSignal
{
    None = 0,
    Secret = 1,
    Email = 2,
    Phone = 4,
    GovernmentId = 8,
    BankAccount = 16,
    PaymentCard = 32,
    InspectionLimit = 64,
}

public static class SensitiveDataHeuristics
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);
    private const RegexOptions Options =
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    private static readonly Regex Email = Pattern(
        @"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,24}\b");
    private static readonly Regex Phone = Pattern(
        @"(?<!\w)(\+?\d{1,3}[-. (]{0,2})?(\(?\d{2,4}\)?[-. ]?){2,4}\d{2,4}(?!\w)");
    private static readonly Regex GovernmentId = Pattern(@"\b\d{3}-\d{2}-\d{4}\b");
    private static readonly Regex BankAccount = Pattern(@"\b[A-Z]{2}\d{2}[A-Z0-9]{11,30}\b");
    private static readonly Regex CardCandidate = Pattern(@"\b(?:\d[ -]?){13,19}\b");

    public static SensitiveDataSignal Scan(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return SensitiveDataSignal.None;
        }

        var signal = SecretRedactor.ContainsSecretShape(text)
            ? SensitiveDataSignal.Secret
            : SensitiveDataSignal.None;
        try
        {
            if (Email.IsMatch(text))
            {
                signal |= SensitiveDataSignal.Email;
            }

            var hasGovernmentId = GovernmentId.IsMatch(text);
            if (hasGovernmentId)
            {
                signal |= SensitiveDataSignal.GovernmentId;
            }

            if (!hasGovernmentId && Phone.Matches(text).Any(IsPhoneShape))
            {
                signal |= SensitiveDataSignal.Phone;
            }

            if (BankAccount.IsMatch(text))
            {
                signal |= SensitiveDataSignal.BankAccount;
            }

            if (CardCandidate.Matches(text).Any(match => PassesLuhn(match.Value)))
            {
                signal |= SensitiveDataSignal.PaymentCard;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            signal |= SensitiveDataSignal.InspectionLimit;
        }

        return signal;
    }

    public static bool ContainsSensitiveData(string? text)
        => Scan(text) != SensitiveDataSignal.None;

    private static bool IsPhoneShape(Match match)
    {
        var digits = match.Value.Count(char.IsDigit);
        var hasShape = match.Value.StartsWith('+')
            || match.Value.Any(character => character is '-' or '.' or ' ' or '(');
        return digits is >= 9 and <= 15 && hasShape;
    }

    private static bool PassesLuhn(string candidate)
    {
        var digits = new string(candidate.Where(char.IsDigit).ToArray());
        if (digits.Length is < 13 or > 19)
        {
            return false;
        }

        var sum = 0;
        var doubleDigit = false;
        for (var index = digits.Length - 1; index >= 0; index--)
        {
            var digit = digits[index] - '0';
            if (doubleDigit)
            {
                digit *= 2;
                if (digit > 9)
                {
                    digit -= 9;
                }
            }

            sum += digit;
            doubleDigit = !doubleDigit;
        }

        return sum % 10 == 0;
    }

    private static Regex Pattern(string pattern) => new(pattern, Options, RegexTimeout);
}
