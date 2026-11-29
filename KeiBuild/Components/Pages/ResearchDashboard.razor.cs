using System.Security.Claims;
using KeiBuild.Ingestion;
using KeiBuild.Research.Data;
using KeiBuild.Research.Execution;
using KeiBuild.ResearchAdmin;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace KeiBuild.Components.Pages;

public partial class ResearchDashboard : IAsyncDisposable
{
    [Inject] private ResearchManager Manager { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Auth { get; set; } = null!;
    private static readonly string[] Tabs = ["Overview", "Coverage", "Sources", "Source review", "Knowledge"];
    private static readonly (WorkState, string)[] QueueLabels = [(WorkState.Pending,"Queued"), (WorkState.Running,"Processing"),
        (WorkState.Blocked,"Blocked"), (WorkState.Failed,"Failed")];
    private readonly CancellationTokenSource lifetime = new();
    private Task? loop;
    private ClaimsPrincipal user = new();
    private List<CampaignChoice> choices = [CampaignChoice.Default];
    private string campaign = CampaignChoice.Default.Name, tab = "Overview", filter = "", appliedFilter = "", note = "";
    private string discovery = "codex", extractor = "codex";
    private int minutes = 480, searches = 16, pages = 12, extractions = 6, page;
    private bool conflictsOnly, publisherScope, busy;
    private int revision;
    private string? error, databaseError, settingsLoadedFor;
    private DashboardSnapshot? snapshot;
    private CoverageReport? coverage;
    private List<SourceRow> sources = [];
    private List<KnowledgeClaim> claims = [];
    private ClaimRow? detail;
    private SourceRow? selectedSource;
    private CampaignChoice Target => choices.FirstOrDefault(c => c.Name == campaign) ?? CampaignChoice.Default;
    private bool Active => snapshot?.Session is { EndedAt: null } s && ResearchManager.Alive(s);
    private bool CanStart => Manager.Ready && databaseError == null && !Active && !Manager.Status.Busy && !busy;
    private bool CanStop => Active && snapshot?.StopRequested == false && !Manager.Status.Busy;
    private bool HasNext => (tab == "Knowledge" ? claims.Count : sources.Count) > DashboardReport.PageSize;
    private bool CanReview => !Active && !busy && !Manager.Status.Busy && !string.IsNullOrWhiteSpace(note);
    private string StateLabel => Manager.Status.Busy ? Manager.Status.Stage! : Manager.Status.Error != null || error != null || databaseError != null ? "Needs attention" :
        !Manager.Ready ? "Setup required" : snapshot is { Session: null, StopRequested: false, LastStopReason: not null } ? "Paused" : ResearchManager.State(snapshot?.Session, snapshot?.StopRequested == true, Active);
    private string Elapsed => snapshot?.Session is { EndedAt: null } && !Active ? "Unknown (worker exited)" : snapshot?.Session is {} s ? ((s.EndedAt ?? DateTimeOffset.UtcNow) - s.StartedAt).ToString(@"d\d\ hh\:mm\:ss") : "—";
    private static string When(DateTimeOffset? at) => at?.ToLocalTime().ToString("MMM d, HH:mm:ss") ?? "—";

    protected override async Task OnInitializedAsync()
    {
        user = (await Auth.GetAuthenticationStateAsync()).User;
        Manager.Initialize(user);
        await Refresh();
        loop = PollAsync(lifetime.Token);
    }

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
                await InvokeAsync(async () => { if (!busy) await Refresh(); StateHasChanged(); });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task Refresh(bool loadLibrary = false)
    {
        if (!Manager.Ready || lifetime.IsCancellationRequested) return;
        var selection = revision;
        var name = campaign;
        try
        {
            await using var db = Manager.Open(user);
            var ct = lifetime.Token;
            var report = new DashboardReport(db);
            var models = await Manager.ChoicesAsync(db, ct);
            var current = await report.ReadAsync(name, ct);
            if (selection != revision) return;
            databaseError = null;
            choices = models;
            if (settingsLoadedFor != name)
            {
                settingsLoadedFor = name;
                var last = current?.Session;
                minutes = last?.Minutes ?? 480; searches = last?.Searches ?? 16;
                pages = last?.Pages ?? 12; extractions = last?.Extractions ?? 6;
                discovery = last?.Discovery is "brave" or "crossref" ? last.Discovery : "codex";
                extractor = last?.Extraction.StartsWith("OpenAI/", StringComparison.OrdinalIgnoreCase) == true ? "openai" : "codex";
            }
            var changed = current?.Totals != snapshot?.Totals || current?.Usage != snapshot?.Usage ||
                current?.LastSuccess != snapshot?.LastSuccess || current?.Session?.Outcome != snapshot?.Session?.Outcome;
            snapshot = current;
            if (current != null && tab != "Overview" && (loadLibrary || changed || tab == "Coverage" && coverage == null))
            {
                var id = await db.Campaigns.Where(c => c.Name == name).Select(c => c.Id).SingleAsync(ct);
                if (tab == "Coverage")
                {
                    var next = await new CampaignReport(db).CoverageAsync(id, ct);
                    if (selection == revision) coverage = next;
                }
                else if (tab == "Knowledge")
                {
                    var next = await report.ClaimsAsync(id, appliedFilter, conflictsOnly, page, ct);
                    if (selection == revision) claims = next;
                }
                else
                {
                    var next = await report.SourcesAsync(id, appliedFilter, tab == "Source review", page, ct);
                    if (selection == revision) sources = next;
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception) when (!lifetime.IsCancellationRequested)
        {
            if (selection != revision) return;
            snapshot = null;
            databaseError = "Cannot read the research database. Check Docker Desktop and use Retry setup to check connectivity and migrations.";
        }
    }

    private void Control(WorkerAction action)
    {
        error = null;
        try { Manager.Begin(user, action, campaign, new(minutes, searches, pages, extractions, discovery, extractor)); }
        catch (Exception ex) { ShowError(ex); }
    }

    private void ShowError(Exception ex) => error = ex is IngestionException ? ex.Message :
        ex is UnauthorizedAccessException ? "Reconnect this browser as the local operator." :
        "Cannot read the research database. Verify Docker Desktop and use Retry setup to check migrations and connectivity.";
    private void ClearDetail() { detail = null; selectedSource = null; note = ""; publisherScope = false; }
    private async Task ChangeCampaign()
    {
        snapshot = null;
        coverage = null;
        await Switch("Overview");
    }
    private async Task Switch(string view)
    {
        tab = view; filter = appliedFilter = ""; conflictsOnly = false; page = 0; sources.Clear(); claims.Clear();
        ClearDetail(); revision++; await Refresh(true);
    }
    private async Task Filter() { appliedFilter = filter; page = 0; ClearDetail(); revision++; await Refresh(true); }
    private async Task Page(int delta) { page = Math.Max(0, page + delta); ClearDetail(); revision++; await Refresh(true); }
    private void InspectSource(SourceRow source) { ClearDetail(); selectedSource = source; }
    private async Task InspectClaim(Guid id)
    {
        var selection = ++revision;
        ClearDetail();
        try
        {
            await using var db = Manager.Open(user);
            var row = await new CampaignStore(db).FindAsync(campaign, lifetime.Token);
            var result = await new DashboardReport(db).DetailAsync(row.Id, id, lifetime.Token);
            if (selection == revision) detail = result;
        }
        catch (Exception ex) { ShowError(ex); }
    }
    private async Task Decide(bool approve)
    {
        if (!CanReview || (selectedSource?.Id ?? detail?.Claim.Id) is not Guid id) return;
        busy = true;
        try
        {
            await Manager.ReviewAsync(user, campaign, id, selectedSource != null, approve, publisherScope, note, lifetime.Token);
            ClearDetail(); error = null; await Refresh(true);
        }
        catch (Exception ex) { ShowError(ex); }
        finally { busy = false; }
    }
    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        if (loop != null) await loop;
        lifetime.Dispose();
    }
}

