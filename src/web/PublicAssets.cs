using Microsoft.AspNetCore.Mvc.ViewFeatures;

internal static class PublicAssets
{
    public static IServiceCollection AddPublicAssetCompression(this IServiceCollection services) =>
        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.MimeTypes = ["text/css", "text/javascript", "application/javascript", "image/svg+xml"];
        });

    public static void UsePublicAssets(this WebApplication app)
    {
        app.UseWhen(context =>
        {
            var path = context.Request.Path;
            return path.StartsWithSegments("/css") || path.StartsWithSegments("/js") ||
                path.StartsWithSegments("/images") && path.Value!.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
        }, branch => branch.UseResponseCompression());

        var versions = app.Services.GetRequiredService<IFileVersionProvider>();
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = file =>
            {
                var request = file.Context.Request;
                var version = request.Query["v"];
                var path = request.PathBase.Add(request.Path).ToUriComponent();
                var immutable = version.Count == 1 && version[0] is { Length: 43 } hash &&
                    string.Equals(versions.AddFileVersionToPath(request.PathBase, path), $"{path}?v={hash}",
                        StringComparison.Ordinal);
                file.Context.Response.Headers.CacheControl = immutable
                    ? "public, max-age=31536000, immutable" : "public, max-age=3600";
            }
        });
    }
}
