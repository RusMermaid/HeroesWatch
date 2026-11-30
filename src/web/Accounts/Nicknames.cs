using System.Globalization;
using System.Text;

namespace HeroesWatch.Web.Accounts;

internal sealed record LocalNickname(string Display, string Key)
{
    // A forum handle may itself disclose an email address. Only the member can choose to display it.
    public static LocalNickname? FromForumHandle(string? handle) =>
        Parse(handle) is { } name && !name.Key.Contains('@') ? name : null;

    public static LocalNickname? Parse(string? input)
    {
        if (input is null || input.Length > 256)
            return null;

        var trimmed = input.Trim(' ');
        if (trimmed.Length == 0 || !IsVisibleName(trimmed))
            return null;

        var display = trimmed.Normalize(NormalizationForm.FormC);
        var compatible = display.Normalize(NormalizationForm.FormKC);
        if (display.Length > 64 || !IsVisibleName(compatible))
            return null;

        // Match compatibility forms and repeated spaces. Decompose before case conversion
        // so accented letters fold consistently; .NET's simple uppercase does not expand sharp S.
        var key = string.Join(' ', compatible.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Normalize(NormalizationForm.FormKD)
            .Replace("ß", "SS", StringComparison.Ordinal)
            .Replace("ẞ", "SS", StringComparison.Ordinal)
            .ToUpperInvariant()
            .Normalize(NormalizationForm.FormKC);
        return new(display, key);
    }

    private static bool IsVisibleName(string value)
    {
        var hasBase = false;
        foreach (var rune in value.EnumerateRunes())
        {
            var code = rune.Value;
            if (code == ' ')
            {
                hasBase = false;
                continue;
            }

            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator or UnicodeCategory.SpaceSeparator)
                return false;

            // Some otherwise invisible characters have a letter, mark or symbol category.
            if (code is '<' or '>' or 0x034f or 0x115f or 0x1160 or 0x2800 or 0x3164 or 0xffa0 or 0xfffd
                or >= 0x180b and <= 0x180f or >= 0xfe00 and <= 0xfe0f or >= 0xe0100 and <= 0xe01ef)
                return false;

            if (category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark)
            {
                if (!hasBase)
                    return false;
            }
            else
            {
                hasBase = true;
            }
        }
        return hasBase;
    }
}
