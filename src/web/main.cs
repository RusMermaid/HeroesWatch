using System.Net;
using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;

public static class Program
{
    public static void Main(string[] args)
    {
        var accountCommand = args.FirstOrDefault() == "accounts";
        var builder = WebApplication.CreateBuilder(accountCommand ? Array.Empty<string>() : args);

        builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
        var dataDirectory = AccountPaths.DataDirectory(builder.Configuration, builder.Environment);
        var store = AccountStore.FromConfiguration(dataDirectory, builder.Configuration, builder.Environment, accountCommand);
        store.Initialize();
        if (accountCommand)
        {
            Environment.ExitCode = CommunityRosterCommand.Run(args, store);
            return;
        }

        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<CommunityReputationReader>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<CommunityReputationRefreshQueue>();
        builder.Services.AddHostedService(services => services.GetRequiredService<CommunityReputationRefreshQueue>());
        builder.Services.AddSingleton<MemberSession>();
        builder.Services.AddSingleton<SignInMail>();
        builder.Services.AddSingleton<ExternalSignIn>();
        builder.Services.AddDataProtection()
            .SetApplicationName("HeroesWatch.Web")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownProxies.Add(IPAddress.Loopback);
            options.KnownProxies.Add(IPAddress.IPv6Loopback);
        });
        // OAuth callbacks can carry short-lived authorization codes in their query strings.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                var dev = builder.Environment.IsDevelopment();
                options.Cookie.Name = dev ? "HeroesWatch.Development.Session" : "__Host-HeroesWatch.Session";
                options.Cookie.Path = "/";
                options.Cookie.HttpOnly = true;
                options.Cookie.IsEssential = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.Cookie.SecurePolicy = dev ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
                options.LoginPath = "/login";
                options.AccessDeniedPath = "/login";
                options.ExpireTimeSpan = TimeSpan.FromDays(1);
                options.SlidingExpiration = true;
                // Each authenticated page starts a fresh idle window, including tickets from the previous policy.
                options.Events.OnValidatePrincipal = async context =>
                {
                    var now = context.Options.TimeProvider!.GetUtcNow();
                    var idleWindow = context.Options.ExpireTimeSpan;
                    if (context.Properties.IssuedUtc is not { } lastActivity || now - lastActivity >= idleWindow)
                    {
                        context.RejectPrincipal();
                        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                        return;
                    }
                    MemberSession.MinimizeSessionClaims(context);
                    context.Properties.IssuedUtc = now;
                    context.Properties.ExpiresUtc = now + idleWindow;
                    context.Properties.IsPersistent = true;
                    context.ShouldRenew = true;
                };
            })
            .AddHeroesWatchExternalSignIn(builder.Configuration);
        builder.Services.AddAuthorization();
        builder.Services.AddPublicAssetCompression();
        builder.Services.AddRazorPages();
        builder.Services.AddAntiforgery(options =>
        {
            var dev = builder.Environment.IsDevelopment();
            options.Cookie.Name = dev ? "HeroesWatch.Development.Antiforgery" : "__Host-HeroesWatch.Antiforgery";
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = dev ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        });

        var app = builder.Build();

        app.UseForwardedHeaders();
        app.UsePublicAssets();
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var path = context.Request.Path;
                if (context.User.Identity?.IsAuthenticated == true || path.StartsWithSegments("/login") ||
                    path.StartsWithSegments("/account") || path == "/signin-google" || path == "/signin-yandex")
                {
                    context.Response.Headers.CacheControl = "private, no-store";
                    context.Response.Headers["Referrer-Policy"] = "no-referrer";
                }
                return Task.CompletedTask;
            });
            await next();
        });
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapGet("/healthz", () => Results.Text("Healthy", "text/plain"));
        app.MapRazorPages();

        app.Run();
    }
}
