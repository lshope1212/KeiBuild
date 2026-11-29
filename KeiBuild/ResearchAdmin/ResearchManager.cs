using System.Diagnostics;
using System.Security.Claims;
using KeiBuild.Ingestion;
using KeiBuild.Research.Data;
using KeiBuild.Research.Execution;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace KeiBuild.ResearchAdmin;

public sealed record CampaignChoice(string Name, string Model, string Chassis, string Engine)
{
    public static CampaignChoice Default { get; } = new("ha4-live", "Honda Acty Truck", "HA4", "E07A");
}
public sealed record LauncherStatus(bool Busy, string? Stage = null, string? Error = null);

public sealed class ResearchManager(LocalOperator access, IWorkerLauncher launcher)
{
    private readonly Lock gate = new();
    private volatile string? connection;
    private volatile LauncherStatus status = new(false);
    private bool initialized;
    public LauncherStatus Status => status;
    public bool Ready => connection != null;

    public void Authorize(ClaimsPrincipal principal)
    {
        if (!access.Enabled || !principal.IsInRole("ResearchOperator")) throw new UnauthorizedAccessException();
    }

    public ResearchDb Open(ClaimsPrincipal principal)
    {
        Authorize(principal);
        var db = new ResearchDb(ResearchDb.Options(connection ?? throw new IngestionException("Prepare PostgreSQL to open the research database.")));
        db.Database.SetCommandTimeout(8);
        return db;
    }

    public void Initialize(ClaimsPrincipal principal)
    {
        Authorize(principal);
        lock (gate)
        {
            if (initialized) return;
            initialized = true;
            Begin(principal, WorkerAction.Prepare, CampaignChoice.Default.Name, new());
        }
    }

    public void Begin(ClaimsPrincipal principal, WorkerAction action, string campaign, SessionSettings settings)
    {
        Authorize(principal);
        if (!Enum.IsDefined(action)) throw new IngestionException("Unknown worker action.");
        settings.Validate();
        lock (gate)
        {
            if (status.Busy) return;
            status = new(true, action == WorkerAction.Stop ? "Requesting a safe stop" : "Preparing");
        }
        _ = RunAsync();
        async Task RunAsync()
        {
            try
            {
                if (action != WorkerAction.Prepare)
                {
                    await using var db = Open(principal);
                    if (campaign != CampaignChoice.Default.Name && !await db.Campaigns.AnyAsync(c => c.Name == campaign && c.Mode == CampaignMode.Live))
                        throw new IngestionException("Select an existing live campaign.");
                    if (action is WorkerAction.Start or WorkerAction.Resume)
                    {
                        var active = await db.Sessions.AsNoTracking().Where(s => s.EndedAt == null).OrderByDescending(s => s.StartedAt).FirstOrDefaultAsync();
                        if (active != null && Alive(active))
                        {
                            if (!await db.Campaigns.AnyAsync(c => c.Id == active.CampaignId && c.Name == campaign))
                                throw new IngestionException("Stop the other active campaign before switching workers.");
                            status = new(false);
                            return;
                        }
                    }
                }
                var result = await launcher.RunAsync(action, campaign, settings, phase => status = new(true, phase), CancellationToken.None);
                if (action == WorkerAction.Prepare)
                {
                    var builder = new NpgsqlConnectionStringBuilder(result) { Timeout = 5, CommandTimeout = 8, IncludeErrorDetail = false };
                    connection = builder.ConnectionString;
                }
                status = new(false);
            }
            catch (Exception ex)
            {
                status = new(false, Error: ex is IngestionException ? ex.Message : ex is OperationCanceledException ?
                    "Setup timed out. Check Docker Desktop and provider access, then retry." :
                    "Cannot reach the worker or database. Check Docker Desktop and retry setup.");
            }
        }
    }

    public static bool Alive(WorkerSession session)
    {
        if (session.Machine != Environment.MachineName) return false;
        try
        {
            using var process = Process.GetProcessById(session.ProcessId);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == session.ProcessStartTicks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    public static string State(WorkerSession? session, bool stop, bool alive) =>
        session == null ? (stop ? "Stopped" : "Ready") : session.EndedAt != null ? session.Outcome :
        !alive ? "Interrupted" : stop ? "Stopping" : "Running";

    public async Task<List<CampaignChoice>> ChoicesAsync(ResearchDb db, CancellationToken ct)
    {
        var rows = await (from c in db.Campaigns join v in db.VehicleVariants on c.VehicleVariantId equals v.Id
                          join m in db.VehicleModels on v.VehicleModelId equals m.Id where c.Mode == CampaignMode.Live
                          orderby c.Name != CampaignChoice.Default.Name, c.Name select new CampaignChoice(c.Name, m.Make + " " + m.Model, v.Chassis, v.Engine)).Take(100).ToListAsync(ct);
        if (rows.All(c => c.Name != CampaignChoice.Default.Name)) rows.Insert(0, CampaignChoice.Default);
        return rows;
    }

    public async Task ReviewAsync(ClaimsPrincipal principal, string campaign, Guid id, bool source, bool approve, bool hostScope, string basis, CancellationToken ct)
    {
        Authorize(principal);
        if (string.IsNullOrWhiteSpace(basis) || basis.Length > 2000 || basis.Any(char.IsControl)) throw new IngestionException("Enter a short, documented review note.");
        await using var db = Open(principal);
        var store = new CampaignStore(db);
        await using var lease = await store.LockAsync(ct);
        var row = await store.FindAsync(campaign, ct);
        if (row.Mode != CampaignMode.Live) throw new IngestionException("Select a live campaign.");
        if (source) await new DashboardReport(db).ReviewSourceAsync(row, id, approve, hostScope, basis, ct);
        else
        {
            if (!await db.Evidence.AnyAsync(e => e.ClaimId == id, ct)) throw new IngestionException("This claim has no supporting passage.");
            await store.ReviewAsync(row, id, approve ? Decision.Approved : Decision.Rejected, basis.Trim(), ct);
        }
    }
}

