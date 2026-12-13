using System.Threading.RateLimiting;

internal static class RequestAdmission
{
    // Xray and nginx share a loopback peer. Use only fixed workload classes, never forwarded
    // addresses, raw URLs, cookies or member identifiers as partition keys.
    private enum Work { Login, Mail, Callback, Continuation, AccountWrite, Logout, AccountRead, Browse }

    internal static IServiceCollection AddRequestAdmission(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, Work>(context =>
                RateLimitPartition.GetConcurrencyLimiter(Classify(context.Request), static work => new()
                {
                    QueueLimit = 0,
                    PermitLimit = work switch
                    {
                        Work.Login => 6,
                        Work.Mail => 3,
                        Work.Callback => 4,
                        Work.Continuation => 5,
                        Work.AccountWrite => 4,
                        Work.Logout => 2,
                        Work.AccountRead => 6,
                        Work.Browse => 24,
                        _ => throw new ArgumentOutOfRangeException(nameof(work))
                    }
                }));
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (rejection, _) =>
            {
                var headers = rejection.HttpContext.Response.Headers;
                headers.CacheControl = "private, no-store";
                headers["Referrer-Policy"] = "no-referrer";
                headers.RetryAfter = "2";
                return ValueTask.CompletedTask;
            };
        });

    private static Work Classify(HttpRequest request)
    {
        if (request.Path == "/signin-google" || request.Path == "/signin-yandex")
            return Work.Callback;

        var page = request.RouteValues["page"] as string;
        var login = string.Equals(page, "/Login", StringComparison.OrdinalIgnoreCase);
        if (!login && !string.Equals(page, "/Account", StringComparison.OrdinalIgnoreCase))
            return Work.Browse;

        // Match Razor Pages' handler selection, including the first value of repeated keys.
        var handler = request.RouteValues["handler"] as string;
        if (string.IsNullOrEmpty(handler))
            handler = request.Query["handler"].FirstOrDefault();
        bool Handles(string name) => string.Equals(handler, name, StringComparison.OrdinalIgnoreCase);

        if (HttpMethods.IsPost(request.Method))
        {
            if (Handles(login ? "SendCode" : "LinkProvider"))
                return Work.Mail;
            if (Handles(login ? "Verify" : "ConfirmProviderLink"))
                return Work.Continuation;
            if (!login)
                return Handles("Logout") ? Work.Logout : Work.AccountWrite;
        }
        else if (login && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
            Handles("ExternalComplete"))
        {
            return Work.Continuation;
        }
        return login ? Work.Login : Work.AccountRead;
    }
}
