using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class RequestAdmissionChecks
{
    internal static async Task RunAsync(WebApplication app, HttpClient client, Func<Task> signOut,
        Func<string, Task<HttpResponseMessage>> sendCopiedSession)
    {
        var limiter = app.Services.GetRequiredService<IOptions<RateLimiterOptions>>().Value.GlobalLimiter!;
        // Hold a single lease for a full pool, then pass one request at a time through the real
        // TestServer pipeline. No background traffic, external providers or timing races.
        RateLimitLease Hold(int permits, string page, string? postHandler = null)
        {
            var context = new DefaultHttpContext();
            context.Request.Path = page;
            context.Request.RouteValues["page"] = page;
            context.Request.Method = postHandler is null ? "GET" : "POST";
            if (postHandler is not null)
                context.Request.QueryString = QueryString.Create("handler", postHandler);
            var lease = limiter.AttemptAcquire(context, permits);
            Expect(lease.IsAcquired, $"The fixture can reserve the expected capacity for {page}.");
            return lease;
        }

        async Task Check(HttpMethod method, string path, HttpStatusCode expected = HttpStatusCode.TooManyRequests)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.Add("X-Forwarded-For", "192.0.2.18");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await client.SendAsync(request, timeout.Token);
            Expect(response.StatusCode == expected, $"{method} {path} returned {response.StatusCode}, expected {expected}.");
            if (expected == HttpStatusCode.TooManyRequests)
                Expect(response.Headers.CacheControl is { Private: true, NoStore: true } &&
                    response.Headers.RetryAfter?.Delta == TimeSpan.FromSeconds(2) &&
                    response.Headers.GetValues("Referrer-Policy").Single() == "no-referrer" &&
                    !response.Headers.Contains("Set-Cookie") && (await response.Content.ReadAsByteArrayAsync()).Length == 0,
                    "Busy requests return only private retry instructions before authentication.");
        }

        using (Hold(6, "/Login"))
        {
            await Check(HttpMethod.Get, "/LOGIN/");
            await Check(HttpMethod.Post, "/Login?handler=Provider");
            await Check(HttpMethod.Get, "/login?handler=ExternalComplete", HttpStatusCode.Redirect);
            await Check(HttpMethod.Get, "/", HttpStatusCode.OK);
        }
        using (Hold(3, "/Login", "SendCode"))
        {
            await Check(HttpMethod.Post, "/login/?HANDLER=sendCode&handler=Verify");
            await Check(HttpMethod.Post, "/Account?handler=LinkProvider");
            // No antiforgery token. Verification still reaches the normal antiforgery check.
            await Check(HttpMethod.Post, "/login?handler=Verify", HttpStatusCode.BadRequest);
        }
        using (Hold(4, "/signin-google"))
        {
            await Check(HttpMethod.Get, "/signin-google?code=fixture");
            await Check(HttpMethod.Get, "/SIGNIN-YANDEX");
            await Check(HttpMethod.Get, "/login?handler=ExternalComplete", HttpStatusCode.Redirect);
        }
        using (Hold(5, "/Login", "Verify"))
        {
            await Check(HttpMethod.Post, "/LOGIN?handler=verify");
            await Check(HttpMethod.Get, "/login/?handler=externalcomplete");
            await Check(HttpMethod.Post, "/ACCOUNT/?handler=ConfirmProviderLink");
        }
        using (Hold(4, "/Account", "SaveNickname"))
        {
            await Check(HttpMethod.Post, "/account/?handler=RefreshReputation");
            await signOut();
        }
        using (Hold(2, "/Account", "Logout"))
            await Check(HttpMethod.Post, "/Account/?handler=LOGOUT");
        using (Hold(6, "/Account"))
        {
            // The copied session is now revoked. Authentication would clear it with Set-Cookie.
            using var busy = await sendCopiedSession("/ACCOUNT/");
            Expect(busy.StatusCode == HttpStatusCode.TooManyRequests && !busy.Headers.Contains("Set-Cookie"),
                "Admission happens before member session validation.");
        }
        using (Hold(24, "/"))
        {
            await Check(HttpMethod.Get, "/");
            await Check(HttpMethod.Get, "/css/missing.css");
            await Check(HttpMethod.Get, "/healthz/other");
            await Check(HttpMethod.Get, "/css/fixture.css", HttpStatusCode.OK);
            using var probe = await sendCopiedSession("/healthz");
            Expect(probe.StatusCode == HttpStatusCode.OK && !probe.Headers.Contains("Set-Cookie") &&
                await probe.Content.ReadAsStringAsync() == "Healthy", "The process probe bypasses authentication.");
            await Check(HttpMethod.Get, "/login", HttpStatusCode.OK);
        }
        await Check(HttpMethod.Get, "/healthz/other", HttpStatusCode.NotFound);
        await Check(HttpMethod.Get, "/", HttpStatusCode.OK);
        Console.WriteLine("Verified independent request limits, private rejection, sign-out and health checks.");
    }
}
