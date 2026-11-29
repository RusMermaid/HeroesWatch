using Microsoft.AspNetCore.Authentication;

namespace HeroesWatch.Web.Accounts;

internal static class SignInLifetime
{
    internal const int Minutes = 5;
    internal const int Seconds = Minutes * 60;
    internal static TimeSpan Duration => TimeSpan.FromMinutes(Minutes);

    // The original protected state accompanies the provider identity all the way to completion.
    internal static bool IsCurrent(AuthenticationProperties? properties, DateTimeOffset now) =>
        properties?.IssuedUtc is { } issued && properties.ExpiresUtc is { } expires &&
        issued <= now && now < expires && expires - issued <= Duration;
}
