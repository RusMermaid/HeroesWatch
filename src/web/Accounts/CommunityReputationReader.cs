using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace HeroesWatch.Web.Accounts;

public sealed record PublicForumReputation(string Handle, int QualityPoints, int RedStars, bool IsAuthenticated = false);

public sealed partial class CommunityReputationReader : IDisposable
{
    private const string ForumHost = "heroescommunity.com";
    private const string OwnerLabel = "HC UserName:";
    private const string ScoreLabel = "Quality Count:";
    private const int HeaderLimit = 64 * 1024;
    private static readonly Uri ForumRoot = new($"https://{ForumHost}/");
    private static readonly Encoding ForumEncoding = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan BusyDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromDays(7);
    private static readonly string[] TailLabels =
        ["Post Count:", "Current Email:", "Personal Page of ", "Recent Posts:", "Latest Posts:", "Last 30 posts"];

    private readonly HttpClient client;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim dispatch = new(1, 1);
    private readonly Lock backoff = new();
    private DateTimeOffset nextRequest;

    public CommunityReputationReader() : this(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ActivityHeadersPropagator = null,
        MaxResponseHeadersLength = 16,
        MaxConnectionsPerServer = 2,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        ConnectCallback = ConnectToForumAsync
    }, TimeProvider.System) { }

    internal CommunityReputationReader(HttpMessageHandler handler, TimeProvider clock)
    {
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        this.clock = clock;
    }

    internal static Uri ProfileUri(string handle) =>
        new(ForumRoot, $"member.php3?action=viewprofile&UserName={Uri.EscapeDataString(handle)}");

    public static bool CanReadHandle(string? handle) => NormalizeHandle(handle) is not null;

    private static string? NormalizeHandle(string? handle)
    {
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 64 ||
            handle.Any(c => c is '@' or '/' or '\\' or '?' or '#' or '<' or '>' || char.IsControl(c) ||
                char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator))
            return null;

        try
        {
            var name = handle.Trim().Normalize(NormalizationForm.FormC);
            return name.Length is > 0 and <= 64 ? name : null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public async Task<PublicForumReputation?> ReadAsync(string handle, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (NormalizeHandle(handle) is not { } name)
            return null;
        if (BackingOff())
            return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, ProfileUri(name));
        request.Headers.Accept.ParseAdd("text/html");
        request.Headers.UserAgent.ParseAdd("HeroesWatch/1.0 (+https://heroeswatch.net/privacy)");
        request.Headers.ConnectionClose = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RequestTimeout);
        var acquired = false;
        try
        {
            await dispatch.WaitAsync(deadline.Token);
            acquired = true;
            if (BackingOff())
                return null;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.Headers.TryGetValues("Retry-After", out var advertised))
            {
                var raw = advertised.FirstOrDefault()?.Trim();
                var wait = RetryConditionHeaderValue.TryParse(raw, out var retry) && retry.Date is { } date
                    ? date - clock.GetUtcNow() : SecondsOrFallback(raw);
                PauseFor(wait);
            }
            else if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                PauseFor(BusyDelay);

            if (response.StatusCode != HttpStatusCode.OK ||
                !string.Equals(response.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase) ||
                response.Content.Headers.ContentEncoding.Any(s => !s.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var reading = await ReadHeaderAsync(stream, response.Content.Headers.ContentType!.CharSet, name, deadline.Token);
            // The production handler connects only to the fixed HTTPS origin and validates its certificate.
            return reading is null ? null : reading with { IsAuthenticated = true };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            return null;
        }
        finally
        {
            if (acquired)
                dispatch.Release();
        }
    }

    private async Task<PublicForumReputation?> ReadHeaderAsync(Stream stream, string? charset, string name, CancellationToken token)
    {
        var bytes = new byte[HeaderLimit];
        var scan = new char[HeaderLimit];
        var length = 0;
        while (length < HeaderLimit)
        {
            var count = await stream.ReadAsync(bytes.AsMemory(length, Math.Min(512, HeaderLimit - length)), token);
            if (count == 0)
            {
                CheckBusyPage(scan.AsSpan(0, length));
                return null;
            }
            // A one-byte ASCII view keeps framing offsets independent of the page's character set.
            Encoding.Latin1.GetChars(bytes.AsSpan(length, count), scan.AsSpan(length));
            length += count;
            var source = scan.AsSpan(0, length);
            var headerEnd = source.Length;
            foreach (var marker in TailLabels)
            {
                var offset = source[..headerEnd].IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (offset >= 0)
                    headerEnd = offset;
            }
            var end = CompleteScoreCell(source[..headerEnd]);
            if (end >= 0)
            {
                var encoding = charset?.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase) == true
                    ? Encoding.UTF8 : ForumEncoding;
                return ParseSummary(encoding.GetString(bytes, 0, end), name);
            }
            if (headerEnd < length)
                return null;
        }
        return null;
    }

    private static int CompleteScoreCell(ReadOnlySpan<char> header)
    {
        var owner = header.IndexOf(OwnerLabel, StringComparison.OrdinalIgnoreCase);
        if (owner < 0)
            return -1;
        var score = header[owner..].IndexOf(ScoreLabel, StringComparison.OrdinalIgnoreCase);
        if (score < 0)
            return -1;
        var field = owner + score;
        // The first closing TD ends the label; the second must end the adjacent value cell.
        var cells = CellEnd().EnumerateMatches(header[field..]);
        return cells.MoveNext() && cells.MoveNext() ? field + cells.Current.Index + cells.Current.Length : -1;
    }

    [GeneratedRegex(@"</td\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex CellEnd();

    private PublicForumReputation? ParseSummary(string header, string name)
    {
        // HTML5 repairs broken legacy tables and implicitly closes tags on EOF. A fresh comment
        // must occur immediately AFTER the value cell, proving the cutoff was a real closing tag.
        var boundary = Guid.NewGuid().ToString("N");
        using var document = new HtmlParser().ParseDocument(header + $"<!--{boundary}-->");
        if (HasRefresh(document) ||
            !string.Equals(document.Title?.Trim(), "Heroes Community - Member Profile", StringComparison.OrdinalIgnoreCase))
            return null;

        IElement? ownerTable = null;
        string? ownerName = null;
        foreach (var label in document.QuerySelectorAll("td b"))
        {
            var cell = label.Closest("td")!;
            if (cell.ParentElement?.LocalName != "tr" || cell.ParentElement.FirstElementChild != cell ||
                cell.NextElementSibling is not { LocalName: "td" } value)
                continue;

            var field = label.TextContent.Trim();
            if (field.Equals(OwnerLabel, StringComparison.OrdinalIgnoreCase))
            {
                var names = value.QuerySelectorAll("b");
                if (ownerTable is not null || names.Length != 1 || names[0].ChildElementCount != 0 ||
                    HiddenInTree(names[0]))
                    return null;
                ownerName = NormalizeHandle(names[0].TextContent);
                if (!string.Equals(ownerName, name, StringComparison.OrdinalIgnoreCase))
                    return null;
                ownerTable = cell.Closest("table");
            }
            else if (field.Equals(ScoreLabel, StringComparison.OrdinalIgnoreCase))
            {
                if (ownerName is null || ownerTable is null || cell.Closest("table") != ownerTable ||
                    !cell.QuerySelectorAll("a[href]").Any(a => ForumLink(a.GetAttribute("href"), "faq.php3#red")) ||
                    value.NextSibling is not IComment end || end.Data != boundary)
                    return null;
                if (HiddenInTree(value) || value.QuerySelectorAll("*").Any(e =>
                        e.LocalName is not ("font" or "img" or "b" or "span" or "strong") || IsHidden(e)) ||
                    !int.TryParse(value.TextContent.Trim(), NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out var qualityPoints))
                    return null;

                var icons = value.QuerySelectorAll("img");
                if (icons.Any(icon => !ForumLink(icon.GetAttribute("src"), "images/rta.gif")))
                    return null;
                return new PublicForumReputation(ownerName, qualityPoints, icons.Length);
            }
        }
        return null;
    }

    // Old profile markup can name its own assets with absolute HTTP URLs. These are only parsed as
    // markers inside the authenticated HTTPS response, and the reader never requests them.
    private static bool ForumLink(string? address, string expected) =>
        Uri.TryCreate(ForumRoot, address, out var resolved) &&
        (resolved.Scheme is "http" or "https") && resolved.IsDefaultPort && resolved.UserInfo.Length == 0 &&
        resolved.Host.Equals(ForumHost, StringComparison.OrdinalIgnoreCase) &&
        (resolved.PathAndQuery + resolved.Fragment).Equals("/" + expected, StringComparison.Ordinal);

    private void CheckBusyPage(ReadOnlySpan<char> html)
    {
        if (html.IsEmpty)
            return;
        var head = new HtmlParser().ParseHead(html.ToString());
        using var page = head?.Owner;
        if ((head is null || !HasRefresh(head)) && (html.Contains("Overload Protection", StringComparison.OrdinalIgnoreCase) ||
                                  html.Contains("high volume of traffic", StringComparison.OrdinalIgnoreCase)))
            PauseFor(BusyDelay);
    }

    private bool HasRefresh(IParentNode document)
    {
        var meta = document.QuerySelectorAll("meta[http-equiv]").FirstOrDefault(node =>
            "refresh".Equals(node.GetAttribute("http-equiv"), StringComparison.OrdinalIgnoreCase));
        if (meta is null)
            return false;
        var delay = meta.GetAttribute("content")?.Split(';', 2)[0].Trim();
        PauseFor(SecondsOrFallback(delay));
        return true;
    }

    private static bool HiddenInTree(IElement element)
    {
        for (IElement? current = element; current is not null; current = current.ParentElement)
            if (IsHidden(current))
                return true;
        return false;
    }

    private static bool IsHidden(IElement element) => element.HasAttribute("hidden") ||
        string.Equals(element.GetAttribute("aria-hidden"), "true", StringComparison.OrdinalIgnoreCase) ||
        (element.GetAttribute("style") is { } style && HiddenStyle().IsMatch(style));

    [GeneratedRegex(@"(?:^|;)\s*(?:display\s*:\s*none|visibility\s*:\s*(?:hidden|collapse))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex HiddenStyle();

    private bool BackingOff()
    {
        lock (backoff)
            return clock.GetUtcNow() < nextRequest;
    }

    private static TimeSpan SecondsOrFallback(string? value)
    {
        if (string.IsNullOrEmpty(value) || !value.All(char.IsAsciiDigit))
            return BusyDelay;
        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            seconds >= MaxBackoff.TotalSeconds)
            return MaxBackoff;
        return TimeSpan.FromSeconds(seconds);
    }

    private void PauseFor(TimeSpan delay)
    {
        var ticks = delay <= TimeSpan.Zero ? BusyDelay.Ticks
            : Math.Clamp(delay.Ticks, TimeSpan.TicksPerSecond, MaxBackoff.Ticks);
        var now = clock.GetUtcNow();
        var until = now.AddTicks(Math.Min(ticks, DateTimeOffset.MaxValue.UtcTicks - now.UtcTicks));
        lock (backoff)
        {
            if (until > nextRequest)
                nextRequest = until;
        }
    }

    // Connect to a vetted address directly. DNS is never resolved a second time by the socket.
    private static async ValueTask<Stream> ConnectToForumAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        if (context.DnsEndPoint.Port != ForumRoot.Port ||
            !context.DnsEndPoint.Host.Equals(ForumHost, StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("Unexpected forum origin.");

        var addresses = await Dns.GetHostAddressesAsync(ForumHost, token);
        foreach (var resolved in addresses)
        {
            var address = resolved.IsIPv4MappedToIPv6 ? resolved.MapToIPv4() : resolved;
            if (!IsPublicAddress(address))
                continue;
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, ForumRoot.Port), token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("The public forum is unavailable.");
    }

    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] Reserved = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
        "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(IPNetwork.Parse).ToArray();

    private static bool IsPublicAddress(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork ||
         (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 && GlobalV6.Contains(address))) &&
        !Reserved.Any(network => network.Contains(address));

    public void Dispose()
    {
        client.Dispose();
        dispatch.Dispose();
    }
}
