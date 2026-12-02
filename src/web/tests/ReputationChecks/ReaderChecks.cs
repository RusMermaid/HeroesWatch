using System.Net;
using System.Text;
using HeroesWatch.Web.Accounts;
using Microsoft.AspNetCore.WebUtilities;
using static HeroesWatch.ReputationChecks.Program;

namespace HeroesWatch.ReputationChecks;

internal static class ReaderChecks
{
    private const string Handle = "Moon Knight";
    private const int ReadChunkSize = 512;

    public static async Task RunAsync()
    {
        foreach (var (points, stars) in new[] { (40, 4), (0, 0), (-5, 2) })
        {
            using var proxy = new FixtureForum(handle => FixtureForum.Profile(handle, points, stars));
            var reader = new CommunityReputationReader(proxy, new FixtureClock());
            var result = await reader.ReadAsync(Handle, CancellationToken.None);
            Expect(result is { Handle: Handle, IsAuthenticated: true } && result.QualityPoints == points &&
                result.RedStars == stars, "An authenticated forum response preserves signed points and the actual red-star count.");
            Expect(proxy.Calls == 1, "The profile reader makes a single request.");
        }

        await ExpectUnavailable(handle => FixtureForum.ProfileText(
            FixtureForum.ProfileMarkup(handle, "Unavailable", 1)), "An unknown quality value is unavailable.");
        await ExpectUnavailable(_ => FixtureForum.Profile("Different Reader", 14, 2),
            "A different profile handle cannot answer for the requested member.");
        await ExpectUnavailable(handle => FixtureForum.ProfileText(
            FixtureForum.ProfileMarkup(handle, "14", 1).Replace("Quality Count:", "Post Count:")),
            "A page lacking the quality field is unavailable.");
        await ExpectUnavailable(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "A busy public forum is unavailable.");
        await ExpectUnavailable(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("https://unrelated.example.test/") }
        }, "A redirect is not a readable public profile.");
        using (var insecure = new FixtureForum(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("http://heroescommunity.com/member.php3?action=viewprofile&UserName=Moon%20Knight") }
        }))
        using (var reader = new CommunityReputationReader(insecure, new FixtureClock()))
        {
            Expect(await reader.ReadAsync(Handle, CancellationToken.None) is null && insecure.Calls == 1,
                "A downgrade to the same forum over HTTP stays unavailable without a fallback request.");
        }
        await ExpectUnavailable(_ => throw new HttpRequestException("Fixture TLS negotiation failed."),
            "An unavailable HTTPS connection produces no synthetic score.");
        await ExpectUnavailable(_ => FixtureForum.ProfileText(new string('x', 1024 * 1024)),
            "An excessive response is unavailable.");
        await CheckEarlyFramingAsync();

        using var unused = new FixtureForum(_ => throw new InvalidOperationException("Invalid handle was fetched."));
        var restricted = new CommunityReputationReader(unused, new FixtureClock());
        Expect(await restricted.ReadAsync("https://unrelated.example.test/profile", CancellationToken.None) is null &&
            await restricted.ReadAsync("private@example.test", CancellationToken.None) is null &&
            unused.Calls == 0, "Unsafe handles never reach the forum transport.");
    }

    private static async Task ExpectUnavailable(Func<string, HttpResponseMessage> response, string explanation)
    {
        using var proxy = new FixtureForum(response);
        var reader = new CommunityReputationReader(proxy, new FixtureClock());
        var result = await reader.ReadAsync(Handle, CancellationToken.None);
        Expect(result is null, explanation);
    }

    private static async Task CheckEarlyFramingAsync()
    {
        const string header = """
            <!DOCTYPE html><html><head><title>Heroes Community - Member Profile</title></head><body><table>
            """;
        await ExpectBoundedProfileAsync(header + "<tr><td><b>", "Post Count:", null);
        await ExpectBoundedProfileAsync(header + $"""
            <tr><td><b>HC UserName:</b></td><td><b>{Handle}</b></td></tr>
            <tr><td><b>Quality Count:</b> (<a href="faq.php3#red">FAQ</a>)</td>
            <td><font><tr><td><b>
            """, "Current Email:", null);

        var normal = FixtureForum.ProfileMarkup(Handle, "12", 2);
        var endOfValue = normal.LastIndexOf("</td>", StringComparison.Ordinal) + "</td>".Length;
        await ExpectBoundedProfileAsync(normal[..endOfValue] + "</tr><tr><td><b>", "Post Count:",
            new(Handle, 12, 2, IsAuthenticated: true));
    }

    private static async Task ExpectBoundedProfileAsync(string beforeMarker, string marker,
        PublicForumReputation? expected)
    {
        // Missing fields split the marker over two chunks. A completed result and the later
        // marker share a chunk, so the later label cannot suppress a valid result.
        var markerOffset = expected is null ? ReadChunkSize - 4 : ReadChunkSize / 2;
        var offset = Encoding.UTF8.GetByteCount(beforeMarker) % ReadChunkSize;
        var padding = new string(' ', (markerOffset - offset + ReadChunkSize) % ReadChunkSize);
        var prefix = padding + beforeMarker + marker;
        var markerEnd = Encoding.UTF8.GetByteCount(prefix);
        var readLimit = ((markerEnd + ReadChunkSize - 1) / ReadChunkSize) * ReadChunkSize;
        var body = Encoding.UTF8.GetBytes(prefix + new string('x', 32 * 1024));
        using var readable = new GuardedBody(body, readLimit);
        using var proxy = new FixtureForum(_ => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(readable)
            {
                Headers = { ContentType = new("text/html") { CharSet = "utf-8" } }
            }
        });
        using var reader = new CommunityReputationReader(proxy, new FixtureClock());
        var observed = await reader.ReadAsync(Handle, CancellationToken.None);
        Expect(observed == expected, $"The profile result must respect the {marker} framing boundary.");
        Expect(!readable.ExceededLimit && readable.BytesRead > 0 && readable.BytesRead <= readLimit,
            $"The reader must stop within its current chunk at {marker} without draining the tail.");
    }

    private sealed class GuardedBody(byte[] bytes, int readLimit) : Stream
    {
        public int BytesRead { get; private set; }
        public bool ExceededLimit { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length > ReadChunkSize || BytesRead + buffer.Length > readLimit)
            {
                ExceededLimit = true;
                throw new InvalidOperationException("The reader attempted to consume the later profile body.");
            }
            var count = Math.Min(buffer.Length, bytes.Length - BytesRead);
            bytes.AsSpan(BytesRead, count).CopyTo(buffer);
            BytesRead += count;
            return count;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal sealed class FixtureForum(Func<string, HttpResponseMessage> respond,
    Func<string, CancellationToken, Task>? beforeResponse = null) : HttpMessageHandler
{
    private int calls;
    internal int Calls => Volatile.Read(ref calls);

    internal static HttpResponseMessage Profile(string handle, int points, int stars) =>
        ProfileText(ProfileMarkup(handle, points.ToString(System.Globalization.CultureInfo.InvariantCulture), stars));

    internal static HttpResponseMessage ProfileText(string html) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(html, Encoding.UTF8, "text/html")
    };

    internal static string ProfileMarkup(string handle, string points, int stars)
    {
        var icons = string.Concat(Enumerable.Repeat("""<img src="images/rta.gif">""", stars));
        return $"""
            <!DOCTYPE html><html><head><title>Heroes Community - Member Profile</title></head>
            <body><table>
              <tr><td><font><b>HC UserName:</b></font></td>
                  <td><font><a href="#"><img src="icon.gif"></a><b>{WebUtility.HtmlEncode(handle)}</b></font></td>
                  <th><img src="portrait.gif"></th></tr>
              <tr><td><font><b>Status:</b></font></td><td><font>Tavern Dweller,</font></td></tr>
              <tr><td><font><b>Quality Count:</b><font>(<a href="faq.php3#red">FAQ</a>)</font></font></td>
                  <td><font>{points} {icons}</font></td></tr>
            </table></body></html>
            """;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri ?? throw new InvalidOperationException("Missing profile URI.");
        Expect(request.Method == HttpMethod.Get &&
            uri is { Scheme: "https", Host: "heroescommunity.com", Port: 443, AbsolutePath: "/member.php3" },
            "The reader only uses the fixed HTTPS profile endpoint.");
        var query = QueryHelpers.ParseQuery(uri.Query);
        Expect(query.Count == 2 && query["action"] == "viewprofile" && query["UserName"].Count == 1,
            "The reader sends only the canonical profile action and encoded handle.");
        Interlocked.Increment(ref calls);
        cancellationToken.ThrowIfCancellationRequested();
        var handle = query["UserName"].ToString();
        if (beforeResponse is not null)
            await beforeResponse(handle, cancellationToken);
        return respond(handle);
    }
}
