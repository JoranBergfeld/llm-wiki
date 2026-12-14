using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Wiki.Cli;
using Wiki.Core;
using Wiki.Dashboard;
using Wiki.Tests.Support;
using Xunit;
using static Wiki.Tests.Dashboard.DashboardTests;

namespace Wiki.Tests.Dashboard;

public class DashboardHttpTests
{
    private static async Task<WebApplication> Start(TempVault tv)
    {
        Data(tv.Run("init", tv.Path, "--name", "Tests", "--json"));
        var options = App.CommandTree().Parse(["serve", "--vault", tv.Path, "--lock-timeout", "0"]);
        Assert.Empty(options.Errors);
        Assert.Equal(CommandKind.Host, CommandCatalog.Classify("serve"));
        var app = DashboardServer.Build(Vault.Resolve(tv.Path, _ => null, tv.Path), options, 0,
            builder => builder.WebHost.UseTestServer());
        await app.StartAsync();
        return app;
    }

    private static string[] Snapshot(TempVault tv) => Directory.GetFiles(tv.Path, "*", SearchOption.AllDirectories)
        .Order().Select(file => file + ":" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))))
        .ToArray();

    [Fact]
    public async Task Polling_does_not_change_a_healthy_vault_or_block_the_next_writer()
    {
        using var tv = new TempVault();
        await using var app = await Start(tv);
        using var client = app.GetTestClient();
        var id = Add(tv, "Source");
        Summarize(tv, id, "Notes");
        Data(tv.Run("lint", "--json"));
        Data(tv.Run("category", "propose", "podcast", "--description", "<b>Audio</b>", "--json"));
        var before = Snapshot(tv);
        Assert.Contains("Ingestion", await client.GetStringAsync("/app.js"));
        Assert.Contains(".steps", await client.GetStringAsync("/app.css"));
        Assert.Contains("nav", await client.GetStringAsync("/"));
        for (int i = 0; i < 2; i++)
        {
            using var status = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
            Assert.Equal(1, status.RootElement.GetProperty("counts").GetProperty("registered").GetInt32());
            Assert.DoesNotContain("Raw material", await client.GetStringAsync("/api/sources/" + id));
            using var queue = JsonDocument.Parse(await client.GetStringAsync("/api/reviews"));
            Assert.Equal("<b>Audio</b>", queue.RootElement[0].GetProperty("text").GetString());
        }
        Assert.Equal(before, Snapshot(tv));
        Data(tv.Run("ingest", "advance", id, "--to", "summarized", "--lock-timeout", "0", "--json"));
        using var updated = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
        Assert.Equal(1, updated.RootElement.GetProperty("counts").GetProperty("summarized").GetInt32());
    }

    [Fact]
    public async Task Http_errors_are_problem_details_and_busy_never_returns_an_empty_inventory()
    {
        using var tv = new TempVault();
        await using var app = await Start(tv);
        using var client = app.GetTestClient();
        async Task<JsonElement> Check(HttpResponseMessage response, int status, string code)
        {
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var problem = doc.RootElement;
            Assert.Equal(status, problem.GetProperty("status").GetInt32());
            Assert.Equal(code, problem.GetProperty("code").GetString());
            Assert.EndsWith("#" + code, problem.GetProperty("type").GetString());
            return problem.Clone();
        }
        await Check(await client.PostAsync("/api/status", null), 405, "method-not-allowed");
        await Check(await client.GetAsync("/wiki.yaml"), 404, "not-found");
        await Check(await client.GetAsync("/api/sources/bad"), 400, "invalid-source");
        var missing = new string('0', 26);
        var error = await Check(await client.GetAsync("/api/sources/" + missing), 404, "source-not-found");
        Assert.Equal(missing, error.GetProperty("sourceId").GetString());
        await Check(await client.GetAsync("http://example.org/api/status"), 403, "invalid-host");
        using (File.Open(Path.Combine(tv.Path, ".wiki", "lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            var busy = await Check(await client.GetAsync("/api/status"), 503, "vault-busy");
            Assert.Equal(2, busy.GetProperty("retryAfterSeconds").GetInt32());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/status")).StatusCode);
        File.WriteAllText(Path.Combine(tv.Path, "wiki.yaml"), "broken");
        await Check(await client.GetAsync("/api/status"), 500, "read-failed");
    }

    [Fact]
    public async Task Dashboard_read_recovers_an_interrupted_write_before_listing_sources()
    {
        using var tv = new TempVault();
        await using var app = await Start(tv);
        using var client = app.GetTestClient();
        var path = Path.Combine(tv.Path, "input.md");
        File.WriteAllText(path, "Partial source");
        using (Interrupt.At("written"))
            Assert.NotEqual(0, tv.Run("source", "add", path, "--category", "article", "--title", "Test", "--json").ExitCode);
        var raw = Path.Combine(tv.Path, "raw");
        Assert.NotEmpty(Directory.GetFiles(raw, "*.md", SearchOption.AllDirectories));
        using var recovered = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
        Assert.Empty(recovered.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Empty(Directory.GetFiles(raw, "*.md", SearchOption.AllDirectories));
    }
}
