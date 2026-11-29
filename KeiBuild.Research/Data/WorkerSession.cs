namespace KeiBuild.Research.Data;

public sealed class WorkerSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CampaignId { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EndedAt { get; set; }
    public string Outcome { get; set; } = "Running";
    public string? Detail { get; set; }
    public string Discovery { get; set; } = "";
    public string Extraction { get; set; } = "";
    public int Minutes { get; set; }
    public int Searches { get; set; }
    public int Pages { get; set; }
    public int Extractions { get; set; }
    public int ProcessId { get; set; }
    public long ProcessStartTicks { get; set; }
    public string Machine { get; set; } = Environment.MachineName;
}

