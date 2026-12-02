using System.Globalization;
using System.Net;
using System.Net.Mail;

namespace HeroesWatch.Web.Accounts;

public sealed class SignInMail
{
    private static readonly TimeSpan SubmissionTimeout = TimeSpan.FromSeconds(12);

    private readonly ILogger<SignInMail> logger;
    private readonly string host;
    private readonly int port;
    private readonly MailAddress? sender;
    private readonly string? username;
    private readonly string? password;

    public SignInMail(IConfiguration configuration, ILogger<SignInMail> logger)
    {
        this.logger = logger;
        var settings = configuration.GetSection("Accounts:Mail");
        host = settings["Host"]?.Trim() ?? string.Empty;
        port = ReadPort(settings["Port"]);
        sender = ParseAddress(settings["FromAddress"]);
        username = settings["Username"];
        password = settings["Password"];
    }

    public bool IsConfigured =>
        Uri.CheckHostName(host) != UriHostNameType.Unknown &&
        port is > 0 and <= 65535 and not 465 and not 2465 &&
        sender is not null &&
        !string.IsNullOrWhiteSpace(username) &&
        !string.IsNullOrWhiteSpace(password);

    public Task<bool> TrySendCodeAsync(
        string recipient,
        string code,
        CancellationToken cancellationToken = default)
    {
        if (!IsCode(code))
            return Task.FromResult(false);

        return TrySendAsync(recipient, "Your Heroes Watch sign-in code", $"""
            Your Heroes Watch sign-in code is {code}.

            Enter it in the browser where you requested it. It expires in {SignInLifetime.Minutes} minutes, or sooner if a Google or Yandex sign-in is already in progress.
            If you did not request this code, you can ignore this email.
            """, cancellationToken);
    }

    internal Task<bool> TrySendLinkCodeAsync(string recipient, string provider, string code,
        CancellationToken cancellationToken = default)
    {
        if (ProviderName(provider) is not { } name || !IsCode(code))
            return Task.FromResult(false);

        return TrySendAsync(recipient, "Your Heroes Watch code for adding a sign-in method", $"""
            Your Heroes Watch code to add {name} as a sign-in method is {code}.

            Enter it only in Heroes Watch Account settings in the browser where you requested it. It expires in {SignInLifetime.Minutes} minutes.
            If you did not request this change, you can ignore this email.
            """, cancellationToken);
    }

    internal Task<bool> TrySendProviderLinkedAsync(string recipient, string provider, string eventId,
        CancellationToken cancellationToken)
    {
        if (ProviderName(provider) is not { } name || !Guid.TryParseExact(eventId, "N", out var eventKey))
            return Task.FromResult(false);

        return TrySendAsync(recipient, "A sign-in method was added to your Heroes Watch account", $"""
            {name} was added as a sign-in method for your Heroes Watch account.

            If you did not make this change, open Heroes Watch directly and contact the site operator.
            """, cancellationToken, eventKey.ToString("N"));
    }

    private async Task<bool> TrySendAsync(string recipient, string subject, string body, CancellationToken cancellationToken,
        string? notificationId = null)
    {
        var recipientAddress = ParseAddress(recipient);
        if (!IsConfigured || recipientAddress is null)
            return false;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(SubmissionTimeout);
        using var client = new SmtpClient(host, port)
        {
            Credentials = new NetworkCredential(username, password),
            DeliveryMethod = SmtpDeliveryMethod.Network,
            EnableSsl = true
        };
        using var message = new MailMessage(new MailAddress(sender!.Address, "Heroes Watch"), recipientAddress)
        {
            Subject = subject,
            Body = body
        };
        if (notificationId is not null)
        {
            message.Headers["Message-ID"] = $"<heroeswatch-provider-{notificationId}@{sender.Host}>";
            // Resend additionally deduplicates an accepted retry when its first acknowledgement was lost.
            if (host.TrimEnd('.').Equals("smtp.resend.com", StringComparison.OrdinalIgnoreCase))
                message.Headers["Resend-Idempotency-Key"] = $"provider-linked/{notificationId}";
        }

        try
        {
            await client.SendMailAsync(message, deadline.Token);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("The Heroes Watch email submission timed out.");
            return false;
        }
        catch (SmtpException error)
        {
            // Providers can include the recipient, SMTP credentials or message text in an error.
            logger.LogWarning("The Heroes Watch email submission failed with SMTP status {Status}.",
                error.StatusCode);
            return false;
        }
    }

    private static bool IsCode(string code) => code is { Length: 8 } && code.All(char.IsAsciiDigit);

    private static string? ProviderName(string provider) => provider switch
    {
        "Google" => "Google",
        "Yandex" => "Yandex ID",
        _ => null
    };

    private static int ReadPort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return 587;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) ? result : 0;
    }

    private static MailAddress? ParseAddress(string? value)
    {
        return !string.IsNullOrEmpty(value) && MailAddress.TryCreate(value, out var address) &&
            value.Equals(address.Address, StringComparison.Ordinal)
            ? address
            : null;
    }
}
