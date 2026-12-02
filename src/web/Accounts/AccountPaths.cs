namespace HeroesWatch.Web.Accounts;

public static class AccountPaths
{
    public static string DataDirectory(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var selected = configuration["Accounts:DataDirectory"];
        if (string.IsNullOrWhiteSpace(selected))
        {
            var state = Environment.GetEnvironmentVariable("STATE_DIRECTORY");
            if (!string.IsNullOrWhiteSpace(state))
                selected = Path.Combine(state.Split(Path.PathSeparator)[0], "accounts");
            else
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local))
                    throw new InvalidOperationException("Set Accounts:DataDirectory to a private local directory.");
                selected = Path.Combine(local, "HeroesWatch", "accounts");
            }
        }
        if (!Path.IsPathFullyQualified(selected))
            throw new InvalidOperationException("Accounts:DataDirectory must be an absolute path.");
        return ResolveOutsideWebRoot(selected, environment, "keys", "handoffs", "accounts.sqlite3",
            "accounts.sqlite3-wal", "accounts.sqlite3-shm", "accounts.sqlite3-journal");
    }

    internal static string ResolveOutsideWebRoot(string path, IWebHostEnvironment environment, params string[] children)
    {
        var publicPath = Path.GetFullPath(environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot"));
        var absolute = Path.GetFullPath(path);
        RejectPublicPath(publicPath, absolute);

        var publicTarget = ResolveLinks(publicPath);
        var privateTarget = ResolveLinks(absolute, publicTarget);
        foreach (var child in children)
            ResolveLinks(Path.Combine(privateTarget, child), publicTarget);
        return privateTarget;
    }

    private static void RejectPublicPath(string webRoot, string path)
    {
        var relative = Path.GetRelativePath(webRoot, path);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Use a private account path outside the public web root.");
    }

    // Resolve one component at a time. A symlink's own target can contain parent links or "..",
    // and a fresh state directory may still have a non-existent suffix.
    private static string ResolveLinks(string absolutePath, string? webRoot = null)
    {
        var links = 0;
        var result = Walk(Path.GetPathRoot(absolutePath)!, absolutePath);
        if (webRoot is not null)
            RejectPublicPath(webRoot, result);
        return result;

        string Walk(string directory, string path)
        {
            if (Path.IsPathRooted(path))
            {
                if (!Path.IsPathFullyQualified(path))
                    path = Path.GetFullPath(path, directory);
                directory = Path.GetPathRoot(path)!;
                path = path[directory.Length..];
            }

            foreach (var component in path.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                if (component == ".")
                    continue;
                if (component == "..")
                {
                    directory = Path.GetDirectoryName(directory) ?? directory;
                    continue;
                }

                var next = Path.Combine(directory, component);
                FileSystemInfo entry = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
                if (entry.LinkTarget is { } target)
                {
                    if (webRoot is not null)
                        RejectPublicPath(webRoot, next);
                    if (++links > 40)
                        throw new InvalidOperationException("The account path contains a symbolic-link loop or too many links.");
                    directory = Walk(directory, target);
                }
                else
                    directory = next;
            }
            return directory;
        }
    }
}
