using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace HeroesWatch.Web.Accounts;

// Transient provider and mailbox proofs stay on the private account volume with the data-protection keys.
// A browser receives only a deadline and a 256-bit random reference. The reference itself is never stored.
internal sealed class SignInHandoffs : IDisposable
{
    internal const string Flow = "flow";
    internal const string Provider = "provider";
    private const int Capacity = 4096;
    private const int MaxFileBytes = 24 * 1024;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string directory;
    private readonly IDataProtector protection;
    private readonly TimeProvider clock;
    private readonly Lock gate = new();
    private readonly ITimer timer;

    internal SignInHandoffs(string accountDirectory, IDataProtectionProvider provider, TimeProvider clock)
    {
        directory = Path.Combine(accountDirectory, "handoffs");
        if (OperatingSystem.IsWindows())
            CreateWindowsDirectory(directory);
        else
            Directory.CreateDirectory(directory, PrivateFile | UnixFileMode.UserExecute);
        var folder = new DirectoryInfo(directory);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || !PrivateFilePermissions.IsPrivate(folder))
            throw new InvalidOperationException("Sign-in handoffs require a private, non-linked state directory.");
        this.clock = clock;
        protection = provider.CreateProtector("HeroesWatch.ServerHandoffs.v1");
        SweepExpired();
        timer = clock.CreateTimer(_ => SweepExpired(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    internal string? Save<T>(string purpose, T value, DateTimeOffset expires) where T : class
    {
        var now = clock.GetUtcNow();
        if (expires <= now || expires - now > SignInLifetime.Duration)
            return null;
        var reference = expires.UtcTicks.ToString("x16", CultureInfo.InvariantCulture) +
            Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        if (PathFor(purpose, reference) is not { } path)
            return null;
        var payload = Protector(path).Protect(JsonSerializer.SerializeToUtf8Bytes(value), expires);
        if (payload.Length > MaxFileBytes)
            return null;

        lock (gate)
        {
            try
            {
                // FileShare.None also serializes admission between briefly overlapping app processes.
                using var admission = OpenPrivate(Path.Combine(directory, ".admission"), FileMode.OpenOrCreate);
                if (Directory.EnumerateFiles(directory, "*.state*").Take(Capacity).Count() >= Capacity)
                    return null;
                using var record = OpenPrivate(path, FileMode.CreateNew);
                record.Write(payload);
                return reference;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    internal T? Read<T>(string purpose, string? reference, bool consume = false) where T : class
    {
        if (PathFor(purpose, reference) is not { } path)
            return null;
        string? claimed = null;
        try
        {
            if (consume)
            {
                // A second request bearing the same reference can never claim a second copy.
                var destination = path + ".used";
                File.Move(path, destination);
                claimed = destination;
            }
            using var file = new FileStream(claimed ?? path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaxFileBytes)
                return null;
            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            var clear = Protector(path).Unprotect(bytes, out var expires);
            return clock.GetUtcNow() < expires ? JsonSerializer.Deserialize<T>(clear) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
        finally
        {
            if (claimed is not null)
                TryDelete(claimed);
        }
    }

    internal void Remove(string purpose, string? reference)
    {
        if (PathFor(purpose, reference) is { } path)
            TryDelete(path);
    }

    private string? PathFor(string purpose, string? reference)
    {
        if (reference is not { Length: 80 } || !reference.All(char.IsAsciiHexDigit) ||
            !long.TryParse(reference.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ticks) ||
            ticks <= clock.GetUtcNow().UtcTicks)
            return null;
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(reference)));
        return Path.Combine(directory, $"{reference[..16]}-{purpose}-{digest}.state");
    }

    private ITimeLimitedDataProtector Protector(string path) =>
        protection.CreateProtector(Path.GetFileName(path)).ToTimeLimitedDataProtector();

    private static FileStream OpenPrivate(string path, FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = PrivateFile;
        return new FileStream(path, options);
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsDirectory(string path)
    {
        var folder = new DirectoryInfo(path);
        if (folder.Exists)
            return;
        using var process = WindowsIdentity.GetCurrent();
        var user = process.User ?? throw new InvalidOperationException("The current account could not be identified.");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.Create(acl);
    }

    private void SweepExpired()
    {
        try
        {
            var now = clock.GetUtcNow().UtcTicks;
            foreach (var path in Directory.EnumerateFiles(directory, "*.state*"))
            {
                var name = Path.GetFileName(path);
                if (name.Length > 16 && long.TryParse(name.AsSpan(0, 16), NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture, out var expires) && expires <= now)
                    TryDelete(path);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Expiry is also checked on every read. Retry cleanup on the next tick.
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => timer.Dispose();
}
