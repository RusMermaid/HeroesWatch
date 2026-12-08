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
    internal const string ProviderStart = "start"; // In-flight references from the previous release.
    private const string UsedGuest = "guest-used";
    private const int MaxFileBytes = 24 * 1024;
    private const UnixFileMode PrivateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly string directory;
    private readonly string starts;
    private readonly string continuations;
    private readonly int startCapacity;
    private readonly int continuationCapacity;
    private readonly IDataProtector protection;
    private readonly TimeProvider clock;
    private readonly Lock startGate = new();
    private readonly Lock continuationGate = new();
    private readonly ITimer timer;

    internal SignInHandoffs(string accountDirectory, IDataProtectionProvider provider, TimeProvider clock,
        int startCapacity = 1024, int continuationCapacity = 3072)
    {
        directory = Path.Combine(accountDirectory, "handoffs");
        CreatePrivateDirectory(directory);
        starts = Path.Combine(directory, "starts");
        continuations = Path.Combine(directory, "continuations");
        CreatePrivateDirectory(starts);
        CreatePrivateDirectory(continuations);
        this.startCapacity = startCapacity;
        this.continuationCapacity = continuationCapacity;
        this.clock = clock;
        protection = provider.CreateProtector("HeroesWatch.ServerHandoffs.v1");
        SweepExpired();
        timer = clock.CreateTimer(_ => SweepExpired(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    internal string? Save<T>(string purpose, T value, DateTimeOffset expires, Claim? replacing = null) where T : class
        => SaveRecord(purpose, value, expires, NewReference(expires), replacing);

    internal static string NewReference(DateTimeOffset expires) =>
        expires.UtcTicks.ToString("x16", CultureInfo.InvariantCulture) +
        Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    // Record only a provider-verified challenge. CreateNew rejects another ticket for the same nonce,
    // even in another process. The marker contains no identity and expires with the original state.
    internal bool MarkGuestCallback(string nonce, DateTimeOffset expires) =>
        SaveRecord(UsedGuest, "verified", expires, nonce, null) is not null;

    // Clear verified state on completion, reset or replacement. Retain the empty file until
    // expiry so that replaying the same callback cannot revive it. Unverified starts have no file.
    internal bool CloseGuestCallback(string nonce)
    {
        using var claim = Hold<string>(UsedGuest, nonce, out _);
        return claim?.Consume() == true;
    }

    private string? SaveRecord<T>(string purpose, T value, DateTimeOffset expires, string reference,
        Claim? replacing) where T : class
    {
        var now = clock.GetUtcNow();
        if (expires <= now || expires - now > SignInLifetime.Duration)
            return null;
        if (PathFor(purpose, reference) is not { } path)
            return null;
        var payload = Protector(path).Protect(JsonSerializer.SerializeToUtf8Bytes(value), expires);
        if (payload.Length > MaxFileBytes)
            return null;

        var initial = purpose is ProviderStart or UsedGuest;
        var pool = initial ? starts : continuations;
        var capacity = initial ? startCapacity : continuationCapacity;
        lock (initial ? startGate : continuationGate)
        {
            try
            {
                // A proof already held by this request can be replaced one-for-one in the same pool.
                var alreadyAdmitted = replacing?.UseSlot(pool) == true;
                using var admission = alreadyAdmitted ? null : OpenPrivate(Path.Combine(pool, ".admission"), FileMode.OpenOrCreate);
                if (!alreadyAdmitted && Directory.EnumerateFiles(pool, "*.state*").Take(capacity).Count() >= capacity)
                    return null;
                using var record = OpenPrivate(path, FileMode.CreateNew);
                record.Write(payload);
                record.Flush(flushToDisk: true);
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
        if (!consume)
        {
            if (Find(purpose, reference) is not { } path)
                return null;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return ReadFile<T>(path, file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
        using var claim = Hold<T>(purpose, reference, out var value);
        return claim?.Consume() == true ? value : null;
    }

    internal Claim? Hold<T>(string purpose, string? reference, out T? value) where T : class
    {
        value = null;
        if (Find(purpose, reference) is not { } path)
            return null;
        FileStream? file = null;
        try
        {
            file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            value = ReadFile<T>(path, file);
            if (value is null)
                return null;
            var claim = new Claim(path, file, retainConsumed: purpose == UsedGuest);
            file = null;
            return claim;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
        finally { file?.Dispose(); }
    }

    private T? ReadFile<T>(string path, FileStream file) where T : class
    {
        try
        {
            if (file.Length is <= 0 or > MaxFileBytes || File.Exists(path + ".revoked"))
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
    }

    internal void Remove(string purpose, string? reference)
    {
        if (PathFor(purpose, reference) is not { } path)
            return;
        RemoveRecord(path);
        if (purpose != ProviderStart)
            RemoveRecord(Path.Combine(directory, Path.GetFileName(path)));
    }

    private static void RemoveRecord(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(path))
                return;
            // Windows won't unlink an exclusively held file. A reset still cancels that reference.
            try { using var marker = OpenPrivate(path + ".revoked", FileMode.OpenOrCreate); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    private string? Find(string purpose, string? reference)
    {
        if (PathFor(purpose, reference) is not { } path)
            return null;
        if (File.Exists(path))
            return path;
        if (purpose is ProviderStart or UsedGuest)
            return null;
        // A pre-upgrade reference stays valid for its original five-minute lifetime.
        return Path.Combine(directory, Path.GetFileName(path));
    }

    private string? PathFor(string purpose, string? reference)
    {
        if (reference is not { Length: 80 } || !reference.All(char.IsAsciiHexDigit) ||
            !long.TryParse(reference.AsSpan(0, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var ticks) ||
            ticks <= clock.GetUtcNow().UtcTicks)
            return null;
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(reference)));
        return Path.Combine(purpose is ProviderStart or UsedGuest ? starts : continuations, $"{reference[..16]}-{purpose}-{digest}.state");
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

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
            CreateWindowsDirectory(path);
        else
            Directory.CreateDirectory(path, PrivateFile | UnixFileMode.UserExecute);
        var folder = new DirectoryInfo(path);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) || !PrivateFilePermissions.IsPrivate(folder))
            throw new InvalidOperationException("Sign-in handoffs require a private, non-linked state directory.");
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
        SweepExpired(directory);
        SweepExpired(starts);
        SweepExpired(continuations);
    }

    private void SweepExpired(string pathToSweep)
    {
        try
        {
            var now = clock.GetUtcNow().UtcTicks;
            foreach (var path in Directory.EnumerateFiles(pathToSweep, "*.state*"))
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

    // An exclusive handle is also released by the OS on process termination. Until Consume,
    // the previous encrypted proof remains intact and can be retried after a failed send.
    internal sealed class Claim(string path, FileStream lease, bool retainConsumed) : IDisposable
    {
        private bool consumed;
        private bool slotUsed;
        private bool disposed;

        internal bool UseSlot(string pool)
        {
            if (disposed || slotUsed || Path.GetDirectoryName(path) != pool || !File.Exists(path) || File.Exists(path + ".revoked"))
                return false;
            slotUsed = true;
            return true;
        }

        internal bool Consume()
        {
            if (disposed || consumed || !File.Exists(path) || File.Exists(path + ".revoked"))
                return false;
            try
            {
                lease.SetLength(0);
                lease.Flush(flushToDisk: true);
                consumed = true;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            lease.Dispose();
            if ((consumed && !retainConsumed) || File.Exists(path + ".revoked"))
                TryDelete(path);
        }
    }
}
