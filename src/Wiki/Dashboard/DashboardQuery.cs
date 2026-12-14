using Wiki.Cli.Commands;
using Wiki.Core;
using Wiki.Services;
using Wiki.State;

namespace Wiki.Dashboard;

internal sealed record SourceRow(string Id, string Title, string Category, string Status, string Added, string Stage);
internal sealed record ReviewRow(string Id, string Kind, string Title, string? Reason = null,
    string? Text = null, string? Diff = null, bool? IsUpdate = null);
internal sealed record DashboardStatus(string Name, SourceRow[] Sources, Dictionary<string, int> Counts,
    IssueData[] Issues, ReviewRow[] Reviews);
internal sealed record SourceDetail(string Stage, string? RegisteredAt, string? IntegratedAt,
    string[] Touched, string[] RemainingStates, string[] ExpectedArtifacts, SourceImpactEntry[] Pages, IssueData[] Issues);

// All reads for one response run inside the same CLI read boundary.
internal static class DashboardQuery
{
    public static DashboardStatus Status(Vault vault)
    {
        var ledger = new Ledger();
        ledger.Load(vault);
        var counts = Enum.GetValues<LedgerState>().ToDictionary(LedgerStateX.ToWire, _ => 0);
        counts["unknown"] = 0;
        var rows = new List<SourceRow>();
        foreach (var source in new SourceService().List(vault, null, null))
        {
            // Absence from the unfinished list alone cannot prove completion.
            var stage = ledger.Get(source.Id) is { } entry ? LedgerStateX.ToWire(entry.State) : "unknown";
            if (source.Status == "active") counts[stage]++;
            rows.Add(new(source.Id, source.Title, source.Category, source.Status, source.Added, stage));
        }
        return new(VaultConfig.Load(vault.ConfigPath).Name, rows.ToArray(), counts,
            Findings(vault).Select(IssuesCommand.ToData).ToArray(), Reviews(vault, details: false));
    }

    public static ReviewRow[] Reviews(Vault vault, bool details = true)
    {
        var result = new List<ReviewRow>();
        foreach (var page in new ReviewService().List(vault, includeDiffs: details))
            result.Add(new(page.Id, page.Kind, page.Title, Diff: page.Diff, IsUpdate: page.IsUpdate));
        foreach (var category in new CategoryService().ListProposals(vault, "open"))
            result.Add(new(category.Id, "category", category.CategoryId, details ? category.Rationale : null,
                details ? category.Description : null));
        foreach (var proposal in new SchemaService().List(vault, "open"))
            result.Add(new(proposal.Id, "schema", proposal.Section, details ? proposal.Rationale : null,
                details ? proposal.NewText : null));
        return result.ToArray();
    }

    public static SourceDetail Source(Vault vault, string id)
    {
        var pages = new SourceService().Impact(vault, id).ToArray();
        var ledger = new Ledger();
        ledger.Load(vault);
        var entry = ledger.Get(id);
        var plan = entry is null ? null : new IngestService().Resume(vault, id);
        var slugs = pages.Select(p => p.Slug).ToHashSet(StringComparer.Ordinal);
        var ids = pages.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        // A subject can also be a term, a file name or a persona line. Only
        // interpret it as a page identifier for kinds filed against pages.
        var related = Findings(vault).Where(issue => issue.Status == "open" && (issue.Kind switch
        {
            IssueKind.RenameDrift => ids.Contains(issue.Subject),
            IssueKind.Orphan or IssueKind.DanglingLink or IssueKind.Stale or IssueKind.Oversize or
            IssueKind.NeedsReviewBacklog or IssueKind.PendingBacklog or IssueKind.MissingTags or
            IssueKind.ReviewRejected or IssueKind.Retraction or IssueKind.ContentLoss or
            IssueKind.UnsupportedClaim or IssueKind.BrokenExternalLink => slugs.Contains(issue.Subject),
            _ => false,
        }));
        return new(entry is null ? "unknown" : LedgerStateX.ToWire(entry.State),
            entry?.RegisteredAt, entry?.IntegratedAt, entry?.Touched ?? [],
            plan?.RemainingStates ?? [], plan?.ExpectedArtifacts ?? [], pages,
            related.Select(IssuesCommand.ToData).ToArray());
    }

    private static IReadOnlyList<Issue> Findings(Vault vault)
    {
        var store = new Issues();
        store.Load(vault);
        return store.List(null, null);
    }
}
