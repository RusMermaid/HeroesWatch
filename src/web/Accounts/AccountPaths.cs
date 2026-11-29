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
        var fullPath = Path.GetFullPath(selected);
        var webRoot = environment.WebRootPath ?? Path.Combine(environment.ContentRootPath, "wwwroot");
        var relative = Path.GetRelativePath(webRoot, fullPath);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("Use a private account directory outside the public web root.");
        return fullPath;
    }
}
