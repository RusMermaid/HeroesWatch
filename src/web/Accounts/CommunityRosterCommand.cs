using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace HeroesWatch.Web.Accounts;

public static class CommunityRosterCommand
{
    private const int MaxInputBytes = 4 * 1024 * 1024;
    private const int MaxEntries = 20_000;

    private static readonly JsonSerializerOptions RosterJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static int Run(string[] args, AccountStore store)
    {
        (string? path, bool confirmLegacyConsent) = args switch
        {
            ["accounts", "import-community", "--input", var source] => (source, false),
            ["accounts", "import-community", "--input", var source, "--confirm-legacy-consent"] => (source, true),
            ["accounts", "import-community", "--confirm-legacy-consent", "--input", var source] => (source, true),
            _ => (null, false)
        };
        if (path is null || (path != "-" && !Path.IsPathFullyQualified(path)))
        {
            Console.Error.WriteLine("Usage: accounts import-community --input <absolute-path|-> [--confirm-legacy-consent]");
            return 2;
        }

        try
        {
            using var input = path == "-" ? Console.OpenStandardInput() : File.OpenRead(path);
            var buffer = new byte[MaxInputBytes + 1];
            var length = input.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length > MaxInputBytes)
                return Fail("The roster exceeds the 4 MiB input limit.");

            ReadOnlySpan<byte> json = buffer.AsSpan(0, length);
            if (json.StartsWith(Encoding.UTF8.Preamble))
                json = json[Encoding.UTF8.Preamble.Length..];

            var entries = JsonSerializer.Deserialize<CommunityRosterEntry[]>(json, RosterJson);
            if (entries is null)
                return Fail("The roster must be a JSON array.");
            if (entries.Length > MaxEntries)
                return Fail("The roster exceeds the 20,000-entry limit.");

            var added = store.ImportCommunityRoster(entries, confirmLegacyConsent);
            Console.WriteLine($"Added {added} to the community roster.");
            return 0;
        }
        catch (JsonException)
        {
            return Fail("Invalid roster. Supply a UTF-8 JSON array with exactly one email and one handle string per entry.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Fail("Unable to read the roster input.");
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return Fail("The roster contains an invalid, repeated or conflicting entry.");
        }
        catch (SqliteException)
        {
            return Fail("Unable to save the roster in the account store.");
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}
