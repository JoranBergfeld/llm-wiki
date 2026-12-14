using System.Text.Json;
using Wiki.Core;
using Wiki.Dashboard;
using Wiki.Tests.Support;
using Xunit;

namespace Wiki.Tests.Dashboard;

public class DashboardTests
{
    internal static JsonElement Data(CliResult result)
    {
        Assert.True(result.ExitCode == 0, result.Stdout);
        using var doc = JsonDocument.Parse(result.Stdout.Trim().Split('\n')[^1]);
        return doc.RootElement.GetProperty("data").Clone();
    }

    internal static string Add(TempVault tv, string name)
    {
        var path = Path.Combine(tv.Path, name + ".txt");
        File.WriteAllText(path, "Raw material for " + name);
        return Data(tv.Run("source", "add", path, "--category", "article", "--title", name, "--json"))
            .GetProperty("id").GetString()!;
    }

    internal static string Summarize(TempVault tv, string id, string name)
        => Data(tv.RunStdin("Body of " + name, "page", "upsert", "--type", "summary", "--title", name,
            "--summary", "Summary of " + name, "--sources", id, "--stdin", "--json")).GetProperty("id").GetString()!;

    private static Vault Resolve(TempVault tv) => Vault.Resolve(tv.Path, _ => null, tv.Path);

    [Fact]
    public void Inventory_agrees_with_individual_status_even_after_completion()
    {
        using var tv = new TempVault();
        Data(tv.Run("init", tv.Path, "--name", "Research", "--json"));
        var vault = Resolve(tv);
        Assert.Empty(DashboardQuery.Status(vault).Sources);
        string[] stages = ["registered", "summarized", "integrated", "linted"];
        for (int i = 0; i < stages.Length; i++)
        {
            var id = Add(tv, stages[i]);
            if (i == 0) continue;
            var page = Summarize(tv, id, "Notes " + stages[i]);
            Data(tv.Run("ingest", "advance", id, "--to", "summarized", "--json"));
            if (i == 1) continue;
            Data(tv.Run("ingest", "advance", id, "--to", "integrated", "--touched", page, "--json"));
            if (i == 2) continue;
            Data(tv.Run("lint", "--json"));
            Data(tv.Run("ingest", "advance", id, "--to", "linted", "--json"));
        }
        var removed = Add(tv, "removed");
        Data(tv.Run("source", "retract", removed, "--reason", "withdrawn", "--json"));
        var status = DashboardQuery.Status(vault);
        Assert.Equal("Research", status.Name);
        Assert.Equal(5, status.Sources.Length);
        Assert.Equal(4, status.Counts.Values.Sum());
        Assert.All(stages, stage => Assert.Equal(1, status.Counts[stage]));
        Assert.Equal("retracted", status.Sources.Single(s => s.Id == removed).Status);
        Assert.Equal(Data(tv.Run("issues", "list", "--json")).GetArrayLength(), status.Issues.Length);
        foreach (var source in status.Sources.Where(s => s.Status == "active"))
        {
            var entry = Data(tv.Run("ingest", "status", source.Id, "--json"));
            var plan = Data(tv.Run("ingest", "resume", source.Id, "--json"));
            var detail = DashboardQuery.Source(vault, source.Id);
            Assert.Equal(entry.GetProperty("state").GetString(), source.Stage);
            Assert.Equal(plan.GetProperty("expectedArtifacts").EnumerateArray().Select(e => e.GetString()), detail.ExpectedArtifacts);
            Assert.Equal(entry.GetProperty("touched").EnumerateArray().Select(e => e.GetString()), detail.Touched);
            Assert.Equal(Data(tv.Run("source", "impact", source.Id, "--json")).GetArrayLength(), detail.Pages.Length);
            if (source.Stage == "registered") Assert.Empty(detail.Issues);
            else Assert.Contains(detail.Issues, i => i.Kind == "missing-tags");
        }
    }

    [Fact]
    public void Missing_ledger_and_reconstructed_history_are_distinct()
    {
        using var tv = new TempVault();
        Data(tv.Run("init", tv.Path, "--json"));
        var id = Add(tv, "Notes");
        var vault = Resolve(tv);
        File.Delete(Path.Combine(vault.StateDir, "ledger.json"));
        Assert.Equal(1, DashboardQuery.Status(vault).Counts["unknown"]);
        Assert.Null(DashboardQuery.Source(vault, id).RegisteredAt);
        Data(tv.Run("reindex", "--json"));
        Assert.Equal(1, DashboardQuery.Status(vault).Counts["registered"]);
        Assert.Null(DashboardQuery.Source(vault, id).RegisteredAt);
    }

    [Fact]
    public void Summary_and_full_queue_agree_for_every_review_kind()
    {
        using var tv = new TempVault();
        Data(tv.Run("init", tv.Path, "--review-gate", "--json"));
        Summarize(tv, Add(tv, "Draft"), "Draft page");
        Data(tv.Run("category", "propose", "podcast", "--description", "Podcasts", "--json"));
        Data(tv.RunStdin("Revised", "schema", "propose", "--section", "Session start", "--stdin", "--json"));
        var answer = Data(tv.Run("persona", "interview", "record", "--section", "values", "--answer", "I value craft.", "--json"));
        var transcript = answer.GetProperty("transcript").GetString();
        Data(tv.RunStdin($$$"""
            {"reason":"Interview","considered":[],"changes":[{"op":"add","section":"values","text":"I value craft.",
            "evidence":[{"kind":"owner-stated","path":"{{{transcript}}}","anchor":"a1"}]}]}
            """, "persona", "propose", "--stdin", "--json"));
        var vault = Resolve(tv);
        var overview = DashboardQuery.Status(vault);
        var reviews = DashboardQuery.Reviews(vault);
        Assert.Equal(new[] { "category", "page", "persona", "schema" }, overview.Reviews.Select(r => r.Kind).Order());
        Assert.Equal(overview.Reviews.Select(r => r.Id).Order(), reviews.Select(r => r.Id).Order());
        Assert.Contains("craft", reviews.Single(r => r.Kind == "persona").Diff);
        Assert.Equal("Revised", reviews.Single(r => r.Kind == "schema").Text);
        Assert.Null(reviews.Single(r => r.Kind == "page").Diff);
    }
}
