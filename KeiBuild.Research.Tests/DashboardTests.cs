using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using KeiBuild.Ingestion;
using KeiBuild.Research.Data;
using KeiBuild.Research.Execution;
using KeiBuild.ResearchAdmin;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace KeiBuild.Research.Tests;

[CollectionDefinition("Dashboard database", DisableParallelization = true)]
public sealed class DashboardCollection { }

[Collection("Dashboard database")]
public sealed class DashboardTests
{
    private static readonly ClaimsPrincipal Operator = new(new ClaimsIdentity([new Claim(ClaimTypes.Role, "ResearchOperator")], "test"));
    private static LocalOperator Access(string env = "Development") => new(new TestEnvironment { EnvironmentName = env },
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Research:LocalAdmin"] = "true" }).Build());
    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "";
        public string ApplicationName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public void LocalControlsRejectRemoteHostsOriginsForwardingAndAnonymousUsers()
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Host = new HostString("localhost", 5117);
        ctx.Request.Scheme = "http";
        ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.True(LocalOperator.Local(ctx));
        ctx.Request.Headers.Origin = "https://unrelated.example";
        Assert.False(LocalOperator.Local(ctx));
        ctx.Request.Headers.Remove("Origin");
        ctx.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        Assert.False(LocalOperator.Local(ctx));
        ctx.Request.Headers.Clear();
        ctx.Request.Host = new HostString("public.example");
        Assert.False(LocalOperator.Local(ctx));
        ctx.Request.Host = new HostString("localhost");
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
        Assert.False(LocalOperator.Local(ctx));
        var fake = new FakeLauncher();
        Assert.Throws<UnauthorizedAccessException>(() => new ResearchManager(Access(), fake).Initialize(new ClaimsPrincipal()));
        Assert.Throws<UnauthorizedAccessException>(() => new ResearchManager(Access("Production"), fake).Initialize(Operator));
        Assert.Empty(fake.Actions);
    }

    [Fact]
    public void ProcessIdentityIncludesStartTimeAndRunOutcome()
    {
        using var p = Process.GetCurrentProcess();
        var s = new WorkerSession { ProcessId = p.Id, ProcessStartTicks = p.StartTime.ToUniversalTime().Ticks };
        Assert.True(ResearchManager.Alive(s));
        s.ProcessStartTicks--;
        Assert.False(ResearchManager.Alive(s));
        Assert.Equal("Interrupted", ResearchManager.State(s, false, false));
        Assert.Equal("Stopping", ResearchManager.State(s, true, true));
        s.Outcome = "No eligible work"; s.EndedAt = DateTimeOffset.UtcNow;
        Assert.Equal(s.Outcome, ResearchManager.State(s, false, false));
        Assert.Throws<IngestionException>(() => new SessionSettings(Discovery: "invalid").Validate());
        Assert.Throws<IngestionException>(() => new SessionSettings(Minutes: 10081).Validate());
    }

    [Fact]
    public async Task UnavailableDatabaseAndProviderFailureGiveRecoverableSetupState()
    {
        if (!OperatingSystem.IsWindows()) return;
        var fake = new FakeLauncher();
        var manager = new ResearchManager(Access(), fake);
        manager.Initialize(Operator);
        manager.Initialize(Operator);
        Assert.Single(fake.Actions);
        fake.Result.SetException(new IngestionException("Start Docker Desktop."));
        await Idle(manager);
        Assert.Contains("Docker", manager.Status.Error);
        Assert.False(manager.Ready);
        fake.Reset();
        manager.Begin(Operator, WorkerAction.Prepare, "ha4-live", new());
        fake.Result.SetResult("Host=127.0.0.1;Port=1;Database=offline;Username=test;Pooling=false");
        await Idle(manager);
        manager.Begin(Operator, WorkerAction.Start, "ha4-live", new());
        await Idle(manager);
        Assert.Contains("database", manager.Status.Error);
    }

    [PostgreSqlFact]
    public async Task PagesMetricsReviewsAndLifecycleShareTheExistingStore()
    {
        var connection = Environment.GetEnvironmentVariable("KEIBUILD_RESEARCH_TEST_DB")!;
        await using var db = new ResearchDb(ResearchDb.Options(connection));
        await db.Database.MigrateAsync();
        var store = new CampaignStore(db);
        var name = "dashboard-" + Guid.NewGuid().ToString("N");
        var campaign = await store.StartAsync(name, CampaignMode.Live, default);
        var report = new DashboardReport(db);
        Assert.Null(await report.ReadAsync(name + "missing", default));
        Assert.Equal(0, (await report.ReadAsync(name, default))!.Totals.Sources);
        for (var i = 0; i < 20; i++)
        {
            var r = new DiscoveredResource { CampaignId = campaign.Id, Host = "dashboard.example", Title = $"HA4 {i:D2}",
                Url = $"https://dashboard.example/catalog/{i:D2}", Relevance = 75, Kind = ResourceKind.Technical };
            db.Jobs.Add(new CrawlJob { Resource = r, State = WorkState.Blocked });
            db.Claims.Add(new KnowledgeClaim { CampaignId = campaign.Id, ClaimKey = i.ToString(), GroupKey = i.ToString(), Subject = $"HA4 {i:D2}" });
        }
        await db.SaveChangesAsync();
        var first = await report.SourcesAsync(campaign.Id, "catalog", true, 0, default);
        var second = await report.SourcesAsync(campaign.Id, "catalog", true, 1, default);
        Assert.Equal(5, second.Count);
        Assert.Empty(first.Take(15).Select(r => r.Id).Intersect(second.Select(r => r.Id)));
        Assert.Equal(5, (await report.ClaimsAsync(campaign.Id, "HA4", false, 1, default)).Count);
        Assert.Equal(0, (await report.ReadAsync(name, default))!.Totals.Claims);
        Assert.Empty(await report.SourcesAsync(campaign.Id, "unknown", true, 0, default));
        if (!OperatingSystem.IsWindows()) return;
        var fake = new FakeLauncher(); var manager = new ResearchManager(Access(), fake);
        manager.Initialize(Operator); fake.Result.SetResult(connection); await Idle(manager);
        Assert.Contains(await manager.ChoicesAsync(db, default), c => c.Name == name && c.Chassis == "HA4");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => manager.ReviewAsync(new(), name, first[0].Id, true, true, false, "terms", default));
        await manager.ReviewAsync(Operator, name, first[0].Id, true, false, false, "Publisher prohibits processing", default);
        Assert.True(await db.Policies.AsNoTracking().AnyAsync(p => p.CampaignId == campaign.Id && !p.AllowAi && p.Scope == first[0].Url));
        await manager.ReviewAsync(Operator, name, first[1].Id, true, true, false, "Synthetic permission fixture", default);
        Assert.True(await db.Policies.AsNoTracking().AnyAsync(p => p.CampaignId == campaign.Id && p.AllowEvidence && p.Scope == first[1].Url));
        fake.Reset();
        manager.Begin(Operator, WorkerAction.Start, name, new());
        manager.Begin(Operator, WorkerAction.Start, name, new());
        await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fake.Result.SetException(new IngestionException("Sign in to Codex with ChatGPT.")); await Idle(manager);
        Assert.Contains("ChatGPT", manager.Status.Error);
        foreach (var action in new[] { WorkerAction.Resume, WorkerAction.Stop })
        {
            fake.Reset(); manager.Begin(Operator, action, name, new());
            await fake.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); fake.Result.SetResult(null); await Idle(manager);
        }
        Assert.Equal(new[] { WorkerAction.Prepare, WorkerAction.Start, WorkerAction.Resume, WorkerAction.Stop }, fake.Actions);
    }

    private static async Task Idle(ResearchManager manager)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (manager.Status.Busy) await Task.Delay(20, timeout.Token);
    }
    private sealed class FakeLauncher : IWorkerLauncher
    {
        public List<WorkerAction> Actions { get; } = [];
        public TaskCompletionSource<string?> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Reset() { Result = new(TaskCreationOptions.RunContinuationsAsynchronously); Entered = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        public Task<string?> RunAsync(WorkerAction action, string campaign, SessionSettings settings, Action<string> progress, CancellationToken ct)
        {
            Actions.Add(action); Entered.SetResult(); return Result.Task;
        }
    }
}

