using System.CommandLine;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Wiki.Cli;
using Wiki.Core;

namespace Wiki.Dashboard;

internal sealed record DashboardProblem(string Type, string Title, int Status, string Detail, string Instance,
    string Code, string? SourceId, int? RetryAfterSeconds);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DashboardStatus))]
[JsonSerializable(typeof(SourceDetail))]
[JsonSerializable(typeof(ReviewRow[]))]
[JsonSerializable(typeof(DashboardProblem))]
internal partial class DashboardJson : JsonSerializerContext { }

internal static class DashboardServer
{
    private const string Catalogue = "https://github.com/JoranBergfeld/llm-wiki/blob/main/docs/dashboard-http-errors.md#";

    public static WebApplication Build(Vault vault, ParseResult options, int port,
        Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production",
        });
        // Do not inherit endpoints from appsettings or ASPNETCORE_URLS.
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));
        configure?.Invoke(builder);
        var app = builder.Build();
        app.Run(context => Handle(context, vault, options));
        return app;
    }

    private static async Task Handle(HttpContext context, Vault vault, ParseResult options)
    {
        var request = context.Request;
        var response = context.Response;
        var path = request.Path.Value ?? "/";
        response.Headers.CacheControl = "no-store";
        response.Headers.ContentSecurityPolicy = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; object-src 'none'";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";

        Task Problem(int status, string code, string title, string detail, string? sourceId = null, int? retry = null)
        {
            response.StatusCode = status;
            return response.WriteAsJsonAsync(new DashboardProblem(Catalogue + code, title, status, detail, path,
                code, sourceId, retry), DashboardJson.Default.DashboardProblem, "application/problem+json", context.RequestAborted);
        }

        if (request.Host.Host is not ("127.0.0.1" or "localhost"))
        {
            await Problem(403, "invalid-host", "Unrecognised host", "Open the local URL printed by wiki serve.");
            return;
        }
        if (!HttpMethods.IsGet(request.Method))
        {
            response.Headers.Allow = "GET";
            await Problem(405, "method-not-allowed", "Read-only dashboard", "Only GET is supported.");
            return;
        }

        const string prefix = "/api/sources/";
        var id = path.StartsWith(prefix, StringComparison.Ordinal) ? path[prefix.Length..] : null;
        try
        {
            // Fixed asset names only. The vault is never a static file root.
            switch (path)
            {
                case "/": await Asset(context, "index.html", "text/html"); return;
                case "/app.js": await Asset(context, "app.js", "text/javascript"); return;
                case "/app.css": await Asset(context, "app.css", "text/css"); return;
                case "/api/status":
                    var status = VaultBoundary.Read(vault, options, () => DashboardQuery.Status(vault));
                    await response.WriteAsJsonAsync(status, DashboardJson.Default.DashboardStatus);
                    return;
                case "/api/reviews":
                    var queue = VaultBoundary.Read(vault, options, () => DashboardQuery.Reviews(vault));
                    await response.WriteAsJsonAsync(queue, DashboardJson.Default.ReviewRowArray);
                    return;
            }
            if (id is null || id.Contains('/'))
                await Problem(404, "not-found", "Unknown route", "This dashboard route does not exist.");
            else if (!WikiUlid.IsValid(id))
                await Problem(400, "invalid-source", "Invalid source ID", "Use a source ID from the inventory.");
            else
            {
                var source = VaultBoundary.Read(vault, options, () => DashboardQuery.Source(vault, id));
                await response.WriteAsJsonAsync(source, DashboardJson.Default.SourceDetail);
            }
        }
        catch (VaultBusyException)
        {
            response.Headers.RetryAfter = "2";
            await Problem(503, "vault-busy", "Vault busy", "Another operation holds the vault lock. Try again shortly.", retry: 2);
        }
        catch (ValidationException e) when (id is not null && e.Code == "not-found")
        {
            await Problem(404, "source-not-found", "Source not found", "Refresh the inventory to see current sources.", id);
        }
        catch (Exception) when (!response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            await Problem(500, "read-failed", "Dashboard unavailable", "Check the vault and its configuration using the CLI.");
        }
    }

    private static async Task Asset(HttpContext context, string file, string type)
    {
        using var stream = typeof(DashboardServer).Assembly.GetManifestResourceStream("Wiki.Dashboard.Assets." + file)
            ?? throw new InvalidOperationException("Missing dashboard resource " + file);
        context.Response.ContentType = type + "; charset=utf-8";
        await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
    }
}
