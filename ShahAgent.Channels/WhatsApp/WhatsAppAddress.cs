using System.Text.RegularExpressions;

namespace ShahAgent.Channels;

/// <summary>A phone number, or the user id of someone who hides their number, for example <c>AZ.13491208655302741918</c>.</summary>
internal static partial class WhatsAppAddress
{
    public static bool IsUserId(string value) => UserIdPattern().IsMatch(value);

    /// <summary>Digits only, or null when it can't be a full phone number.</summary>
    public static string? PhoneNumber(string? value)
    {
        if (value is null || !PhonePattern().IsMatch(value.Trim()))
        {
            return null;
        }

        var digits = string.Concat(value.Where(char.IsAsciiDigit));
        return digits.Length is >= 7 and <= 15 ? digits : null;
    }

    [GeneratedRegex(@"^[A-Z]{2}\.(ENT\.)?[A-Za-z0-9]{1,128}\z", RegexOptions.CultureInvariant)]
    private static partial Regex UserIdPattern();

    [GeneratedRegex(@"^\+?[0-9 ()-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PhonePattern();
}
