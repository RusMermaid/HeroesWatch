using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace HeroesWatch.Web.Accounts;

internal static class CommunityProfileDraft
{
    internal static string? ReadDraftHandle(string? input)
    {
        if (input is null || input.Length > 512 || input.Any(IsInvalidProfileCharacter))
            return null;

        var value = input.Trim();
        if (Uri.TryCreate(value, UriKind.Absolute, out var url))
        {
            // Uri normalizes dot segments, backslashes and default ports. Require the exact member route.
            if (url.Scheme is not ("http" or "https") || url.AbsolutePath != "/member.php3" ||
                !value.StartsWith($"{url.Scheme}://heroescommunity.com/member.php3?", StringComparison.OrdinalIgnoreCase) ||
                url.Fragment.Length != 0 || url.Query.Count(c => c == '&') != 1)
                return null;

            var fields = QueryHelpers.ParseQuery(url.Query);
            if (fields.Count != 2 || !fields.TryGetValue("action", out var action) || action.Count != 1 ||
                action[0] != "viewprofile" || !fields.TryGetValue("UserName", out var name) || name.Count != 1 ||
                name[0] is not { } decodedName || decodedName.Any(IsInvalidProfileCharacter))
                return null;

            value = decodedName.Trim();
        }
        return AccountStore.CanImportForumReputation(value) ? value : null;
    }

    private static bool IsInvalidProfileCharacter(char value) =>
        char.IsControl(value) || char.GetUnicodeCategory(value) is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}

// A draft is only an editable suggestion. It never enters a sign-in handoff or a member record.
public sealed partial class MemberSession
{
    private const string DraftCookie = "CommunityDraft";
    private static readonly TimeSpan DraftLifetime = TimeSpan.FromMinutes(15);

    // Guest provider challenges have a browser nonce before there is a server-side flow to read.
    internal bool CanDraftCommunityProfile(HttpContext context) => context.User.Identity?.IsAuthenticated != true &&
        !context.Request.Cookies.ContainsKey(CookieName(context, "Flow"));

    internal bool TrySaveCommunityDraft(HttpContext context, string? input)
    {
        if (!CanDraftCommunityProfile(context) || CommunityProfileDraft.ReadDraftHandle(input) is not { } handle)
            return false;

        var payload = DraftProtector(context).Protect(handle, time.GetUtcNow() + DraftLifetime);
        context.Response.Cookies.Append(CookieName(context, DraftCookie), payload, CookieSettings(context, DraftLifetime));
        return true;
    }

    internal bool HasCommunityDraft(HttpContext context) => ReadCommunityDraft(context) is not null;

    internal string? TakeCommunityDraft(HttpContext context)
    {
        if (context.User.Identity?.IsAuthenticated != true || MemberId(context.User) is null)
            return null;
        ClearCommunityDraft(context);
        return ReadCommunityDraft(context);
    }

    internal void ClearCommunityDraft(HttpContext context)
    {
        var name = CookieName(context, DraftCookie);
        if (context.Request.Cookies.ContainsKey(name))
            context.Response.Cookies.Delete(name, CookieSettings(context, TimeSpan.Zero));
    }

    private string? ReadCommunityDraft(HttpContext context)
    {
        if (context.Request.Cookies[CookieName(context, DraftCookie)] is not { Length: > 0 and <= 512 } payload)
            return null;
        try
        {
            var handle = DraftProtector(context).Unprotect(payload, out var expires);
            return time.GetUtcNow() < expires && AccountStore.CanImportForumReputation(handle) ? handle : null;
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static ITimeLimitedDataProtector DraftProtector(HttpContext context) =>
        context.RequestServices.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("HeroesWatch.CommunityDraft.v1").ToTimeLimitedDataProtector();
}
