using KeiBuild.Catalog;
using KeiBuild.Ingestion;
using KeiBuild.Ingestion.Sources;
using KeiBuild.Research.Data;
using KeiBuild.Research.Discovery;
using Microsoft.EntityFrameworkCore;

namespace KeiBuild.Research.Execution;

public sealed record QueueCount(WorkState State, int Count);
public sealed record Activity(DateTimeOffset At, string Stage, string Item, string? Error);
public sealed record DashboardTotals(int Sources, int Documents, int Claims, int Conflicts);
public sealed record ProviderTotals(long Searches, long Extractions, long DiscoveryInput, long DiscoveryOutput,
    long ExtractionInput, long ExtractionOutput);
public sealed record DashboardSnapshot(DashboardTotals Totals, ProviderTotals Usage, List<QueueCount> Queue,
    WorkerSession? Session, bool StopRequested, string? LastDiscovery, string? LastExtraction, string? LastStopReason,
    List<Activity> Activity, DateTimeOffset? LastSuccess, List<WorkerSession> RecentSessions);
public sealed record SourceRow(Guid Id, string Url, string Title, string Publisher, string? Language, string? Category,
    int Relevance, string? Assessment, WorkState? Job, DateTimeOffset? Retrieved, bool Processed);
public sealed record EvidenceRow(string Url, string Publisher, string Passage, string Locator, DateTimeOffset Retrieved);
public sealed record ClaimRow(KnowledgeClaim Claim, List<EvidenceRow> Evidence, List<string> ConflictingValues);
public sealed record TopicCoverage(string Key, string Title, int SearchesCompleted, int CandidateOrApprovedClaims, int RelevantSources);
public sealed record Followup(string Text, string Language, string? GapReason, WorkState State);
public sealed record EvidenceGap(Guid Id, string Text, Guid? OriginClaimId, string? GapReason, WorkState SearchState, bool Resolved);
public sealed record CoverageReport(IEnumerable<TopicCoverage> Topics, List<Followup> PlannedFollowups,
    IEnumerable<EvidenceGap> UnresolvedGaps, int ResolvedGaps);

public sealed class DashboardReport(ResearchDb db)
{
    public const int PageSize = 15;

    public async Task<DashboardSnapshot?> ReadAsync(string name, CancellationToken ct)
    {
        var campaign = await db.Campaigns.AsNoTracking().SingleOrDefaultAsync(c => c.Name == name && c.Mode == CampaignMode.Live, ct);
        if (campaign == null) return null;
        var id = campaign.Id;
        var runs = db.Runs.Where(r => r.CampaignId == id);
        var resources = db.Resources.Where(r => r.CampaignId == id);
        var versions = db.Versions.Where(v => resources.Any(r => r.Id == v.ResourceId && r.Kind != ResourceKind.Sitemap));
        var claims = db.Claims.Where(c => c.CampaignId == id);
        var totals = new DashboardTotals(await resources.CountAsync(ct), await versions.CountAsync(v => v.ProcessedAt != null, ct),
            await claims.CountAsync(c => db.Evidence.Any(e => e.ClaimId == c.Id), ct),
            await claims.CountAsync(c => c.Conflict && c.State == Decision.Pending, ct));
        var usage = await runs.GroupBy(r => r.CampaignId).Select(g => new ProviderTotals(g.Sum(r => (long)r.Searches),
            g.Sum(r => (long)r.AiCalls), g.Sum(r => r.DiscoveryInputTokens), g.Sum(r => r.DiscoveryOutputTokens),
            g.Sum(r => r.InputTokens), g.Sum(r => r.OutputTokens))).SingleOrDefaultAsync(ct) ?? new(0, 0, 0, 0, 0, 0);
        var states = db.Queries.Where(q => q.CampaignId == id).Select(q => q.State)
            .Concat(db.Jobs.Where(j => j.Resource.CampaignId == id).Select(j => j.State));
        var queue = await states.GroupBy(s => s).Select(g => new QueueCount(g.Key, g.Count())).ToListAsync(ct);
        var searches = from a in db.SearchAttempts join q in db.Queries on a.QueryId equals q.Id where q.CampaignId == id
                       select new { At = a.EndedAt ?? a.StartedAt, Stage = a.EndedAt == null ? "Searching" : "Search", Item = q.Text, a.Error };
        var crawl = from a in db.CrawlAttempts join j in db.Jobs on a.JobId equals j.Id where j.Resource.CampaignId == id
                    select new { At = a.EndedAt ?? a.StartedAt, Stage = a.AiReserved ? "Extraction" : "Collection", Item = j.Resource.Title, a.Error };
        var discoveries = resources.Select(r => new { At = r.DiscoveredAt, Stage = "Discovered", Item = r.Title, Error = (string?)null });
        var operations = searches.Concat(crawl).Concat(discoveries);
        var recent = await operations.OrderByDescending(a => a.At).Take(12).ToListAsync(ct);
        var errors = await searches.Concat(crawl).Where(a => a.Error != null).OrderByDescending(a => a.At).Take(3).ToListAsync(ct);
        var activity = recent.Concat(errors).Distinct().OrderByDescending(a => a.At).Select(a => new Activity(a.At, a.Stage, a.Item, a.Error)).ToList();
        var success = await db.SearchAttempts.Where(a => a.Error == null && runs.Any(r => r.Id == a.RunId)).Select(a => a.EndedAt)
            .Concat(db.CrawlAttempts.Where(a => a.Error == null && runs.Any(r => r.Id == a.RunId)).Select(a => a.EndedAt)).MaxAsync(ct);
        var last = await runs.OrderByDescending(r => r.StartedAt).Select(r => new { r.DiscoveryProvider, r.Provider, r.StopReason }).FirstOrDefaultAsync(ct);
        var sessions = await db.Sessions.AsNoTracking().Where(s => s.CampaignId == id)
            .OrderByDescending(s => s.StartedAt).Take(8).ToListAsync(ct);
        return new(totals, usage, queue, sessions.FirstOrDefault(), campaign.StopRequested,
            last?.DiscoveryProvider, last?.Provider, last?.StopReason, activity, success, sessions);
    }

    public async Task<List<SourceRow>> SourcesAsync(Guid campaign, string filter, bool review, int page, CancellationToken ct)
    {
        var rows = from r in db.Resources.AsNoTracking()
                   join j in db.Jobs on r.Id equals j.ResourceId into jobs from j in jobs.DefaultIfEmpty()
                   where r.CampaignId == campaign && (!review || j.State == WorkState.Blocked)
                   select new { r, Job = (WorkState?)j.State };
        var term = filter.Trim().ToLowerInvariant();
        if (term.Length > 0) rows = rows.Where(x => x.r.Title.ToLower().Contains(term) || x.r.Url.ToLower().Contains(term) ||
            (x.r.Publisher ?? "").ToLower().Contains(term) || (x.r.DiscoveryCategory ?? "").ToLower().Contains(term));
        return await rows.OrderByDescending(x => x.r.Relevance).ThenBy(x => x.r.Url).Skip(Offset(page)).Take(PageSize + 1)
            .Select(x => new SourceRow(x.r.Id, x.r.Url, x.r.Title, x.r.Publisher ?? x.r.Host, x.r.Language, x.r.DiscoveryCategory,
                x.r.Relevance, x.r.Assessment, x.Job, x.r.LastRetrievedAt, db.Versions.Any(v => v.ResourceId == x.r.Id && v.ProcessedAt != null))).ToListAsync(ct);
    }

    public async Task<List<KnowledgeClaim>> ClaimsAsync(Guid campaign, string filter, bool conflicts, int page, CancellationToken ct)
    {
        var term = filter.Trim().ToLowerInvariant();
        return await db.Claims.AsNoTracking().Where(c => c.CampaignId == campaign && (!conflicts || c.Conflict) &&
            (term == "" || c.Subject.ToLower().Contains(term) || c.Attribute.ToLower().Contains(term) || c.Value.ToLower().Contains(term) ||
            (c.PartNumber ?? "").ToLower().Contains(term))).OrderBy(c => c.Subject).ThenBy(c => c.Id)
            .Skip(Offset(page)).Take(PageSize + 1).ToListAsync(ct);
    }

    public async Task<ClaimRow> DetailAsync(Guid campaign, Guid id, CancellationToken ct)
    {
        var claim = await db.Claims.AsNoTracking().SingleAsync(c => c.CampaignId == campaign && c.Id == id, ct);
        var evidence = await (from e in db.Evidence join r in db.Resources on e.Version.ResourceId equals r.Id
                              where e.ClaimId == id orderby e.Version.RetrievedAt descending
                              select new EvidenceRow(r.Url, e.Version.Publisher, e.Passage, e.Locator, e.Version.RetrievedAt)).Take(40).ToListAsync(ct);
        var other = await db.Claims.Where(c => c.CampaignId == campaign && c.GroupKey == claim.GroupKey && c.Id != id)
            .OrderBy(c => c.Id).Select(c => c.Value + " " + (c.Unit ?? "")).Take(20).ToListAsync(ct);
        return new(claim, evidence, other);
    }

    public async Task ReviewSourceAsync(ResearchCampaign campaign, Guid id, bool allow, bool publisherScope, string basis, CancellationToken ct)
    {
        if (campaign.Mode != CampaignMode.Live || string.IsNullOrWhiteSpace(basis) || basis.Length > 2000 || basis.Any(char.IsControl))
            throw new IngestionException("Record the terms URL or written basis for this decision (up to 2,000 characters).");
        var source = await db.Resources.SingleAsync(r => r.Id == id && r.CampaignId == campaign.Id, ct);
        var url = UrlRules.Normalize(source.Url) ?? throw new IngestionException("This source has no supported public HTTPS URL.");
        if (allow && (source.AccessHold != null || SourceEligibility.Unsupported(source.Url)))
            throw new IngestionException("Resolve the access restriction or unsupported format before approving collection.");
        var scope = publisherScope ? url.GetLeftPart(UriPartial.Authority) + "/" : url.AbsoluteUri;
        var existing = await db.Policies.Where(p => p.CampaignId == campaign.Id && p.Scope == scope && !p.Key.StartsWith("auto-"))
            .OrderBy(p => p.AllowFetch).ThenBy(p => p.Key).FirstOrDefaultAsync(ct);
        var rule = new PolicyInput(existing?.Key ?? "publisher-" + SourceEligibility.Key(scope), scope, publisherScope,
            existing?.Publisher ?? source.Publisher ?? source.Host, existing?.Kind ?? SourceKind.Community,
            existing?.Format ?? DocumentFormat.Html, basis.Trim(), allow, allow, allow, allow && existing?.AllowSnapshot == true,
            allow && existing?.ExploreLinks == true, existing?.DelaySeconds ?? 10, existing?.Language, existing?.SitemapUrl);
        await new CampaignStore(db).ApplyPoliciesAsync(campaign, [rule], ct);
    }

    private static int Offset(int page) => checked(Math.Clamp(page, 0, 1_000_000) * PageSize);
}

