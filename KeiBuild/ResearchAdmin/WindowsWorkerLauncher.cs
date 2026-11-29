using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using KeiBuild.Ingestion;

namespace KeiBuild.ResearchAdmin;

public enum WorkerAction { Prepare, Start, Stop, Resume }
public sealed record SessionSettings(int Minutes = 480, int Searches = 16, int Pages = 12, int Extractions = 6,
    string Discovery = "codex", string Extraction = "codex")
{
    public void Validate()
    {
        if (Minutes is < 1 or > 10080 || Searches is < 0 or > 10000 || Pages is < 0 or > 10000 ||
            Extractions is < 0 or > 10000 || Discovery is not ("codex" or "brave" or "crossref") ||
            Extraction is not ("codex" or "openai")) throw new IngestionException("Check the session limits and providers.");
    }
}

public interface IWorkerLauncher
{
    Task<string?> RunAsync(WorkerAction action, string campaign, SessionSettings settings, Action<string> progress, CancellationToken ct);
}

public sealed class WindowsWorkerLauncher(IWebHostEnvironment host) : IWorkerLauncher
{
    public async Task<string?> RunAsync(WorkerAction action, string campaign, SessionSettings settings, Action<string> progress, CancellationToken ct)
    {
        settings.Validate();
        if (!System.Text.RegularExpressions.Regex.IsMatch(campaign, @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}\z"))
            throw new IngestionException("Select a registered campaign.");
        var root = Directory.GetParent(host.ContentRootPath)!.FullName;
        var script = Path.Combine(root, "scripts", "research.ps1");
        if (!OperatingSystem.IsWindows() || !File.Exists(script)) throw new IngestionException("Open the local Windows checkout containing scripts/research.ps1.");
        var pipeName = "keibuild-" + Guid.NewGuid().ToString("N");
        using var pipe = action == WorkerAction.Prepare ? new NamedPipeServerStream(pipeName, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File", script,
            action.ToString().ToLowerInvariant(), "HA4", "-CampaignName", campaign }) info.ArgumentList.Add(arg);
        if (action is WorkerAction.Start or WorkerAction.Resume)
            foreach (var arg in new[] { "-MaxMinutes", settings.Minutes.ToString(CultureInfo.InvariantCulture),
                "-SearchLimit", settings.Searches.ToString(CultureInfo.InvariantCulture), "-PageLimit", settings.Pages.ToString(CultureInfo.InvariantCulture),
                "-AiLimit", settings.Extractions.ToString(CultureInfo.InvariantCulture), "-SearchProvider", settings.Discovery,
                "-ExtractionProvider", settings.Extraction }) info.ArgumentList.Add(arg);
        if (pipe != null) info.Environment["KEIBUILD_DASHBOARD_PIPE"] = pipeName;
        using var process = Process.Start(info) ?? throw new IngestionException("Windows could not start the research launcher.");
        using var drain = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        string problem = "Research startup failed. Check the .NET 10 SDK, local database configuration and launcher logs.";
        async Task ReadAsync(StreamReader stream)
        {
            while (await stream.ReadLineAsync(drain.Token) is { } line)
            {
                if (line.StartsWith("KeiBuild stage: ", StringComparison.Ordinal)) progress(line[16..] switch
                {
                    "PostgreSQL" => "Connecting to PostgreSQL", "Build" => "Building the worker",
                    "Migration" => "Checking database migrations", "Providers" => "Verifying provider access",
                    "Campaign" => "Opening campaign", "Worker" => "Starting the standalone worker", _ => "Preparing"
                });
                foreach (var (term, message) in Diagnostics)
                    if (line.Contains(term, StringComparison.OrdinalIgnoreCase)) { problem = message; break; }
            }
        }
        var stdout = ReadAsync(process.StandardOutput);
        var stderr = ReadAsync(process.StandardError);
        var credential = pipe == null ? Task.FromResult<string?>(null) : ReceiveAsync(pipe, deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            drain.CancelAfter(TimeSpan.FromSeconds(1));
            try { await Task.WhenAll(stdout, stderr); }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            if (process.ExitCode != 0) throw new IngestionException(problem);
            return await credential;
        }
        finally
        {
            await deadline.CancelAsync();
            if (!process.HasExited) process.Kill(); // A worker already detached by the launcher owns its own lifetime.
            try { await Task.WhenAll(stdout, stderr, credential); } catch (OperationCanceledException) { }
        }
    }

    private static async Task<string?> ReceiveAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await pipe.WaitForConnectionAsync(ct);
        using var reader = new StreamReader(pipe);
        return await reader.ReadLineAsync(ct) ?? throw new IngestionException("The database setup did not supply a connection.");
    }

    private static readonly (string, string)[] Diagnostics =
    [
        ("Docker Desktop", "Start Docker Desktop, wait for its engine to become ready, then retry setup."),
        ("database password", "Configure the existing Compose volume password with research.ps1 configure HA4 -Setting Postgres."),
        ("NonInteractive mode", "The existing volume needs its password. Use research.ps1 configure HA4 -Setting Postgres once."),
        ("PostgreSQL", "PostgreSQL is unavailable. Check Docker Desktop, port 5444 and the configured database login."),
        ("ChatGPT login", "Sign in to the native CLI using codex.cmd login, then retry."),
        ("MXC", "The Windows Codex sandbox check failed. Verify the native CLI and Windows sandbox support."),
        ("native Codex", "Install the native Codex CLI or set KEIBUILD_CODEX_EXE to its installed executable."),
        ("Another", "Another writer or launcher owns this database. Wait for its operation or stop the active campaign."),
        ("Brave subscription", "Configure a Brave key or choose Codex discovery."),
        ("OPENAI_API_KEY", "Configure OPENAI_API_KEY or choose Codex extraction.")
    ];
}

