using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace KeiBuild.ResearchAdmin;

public sealed class LocalOperator(IHostEnvironment environment, IConfiguration config)
{
    public bool Enabled => OperatingSystem.IsWindows() && environment.IsDevelopment() && config.GetValue<bool>("Research:LocalAdmin");
    public string PairFile { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KeiBuild", $"dashboard-{Environment.ProcessId}.key");
    private readonly Lock gate = new();
    private string? key;

    public static bool Local(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
        var request = context.Request;
        if (address == null || !IPAddress.IsLoopback(address) ||
            request.Host.Host.ToLowerInvariant() is not ("localhost" or "127.0.0.1" or "[::1]") ||
            request.Headers.Keys.Any(k => k.Equals("Forwarded", StringComparison.OrdinalIgnoreCase) ||
                k.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase))) return false;
        if (request.Headers["Sec-Fetch-Site"] == "cross-site") return false;
        var origin = request.Headers.Origin.ToString();
        return origin == "" || origin.Equals($"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    public void Issue()
    {
        lock (gate)
        {
            if (!Enabled || key != null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(PairFile)!);
            var next = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            File.WriteAllText(PairFile, next);
            key = next;
        }
    }

    public bool Consume(string input)
    {
        lock (gate)
        {
            if (!Enabled || key == null || input.Length != key.Length ||
                !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(input), System.Text.Encoding.UTF8.GetBytes(key))) return false;
            key = null;
            File.Delete(PairFile);
            return true;
        }
    }

    public static void Map(WebApplication app)
    {
        app.MapPost("/research/pair", async (HttpContext ctx, LocalOperator op, IAntiforgery csrf) =>
        {
            if (!op.Enabled || !Local(ctx)) return Results.NotFound();
            try { await csrf.ValidateRequestAsync(ctx); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            if (!op.Consume((await ctx.Request.ReadFormAsync())["code"].ToString().Trim()))
                return Results.LocalRedirect("/research/access?retry=1");
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "Local research operator"),
                new Claim(ClaimTypes.Role, "ResearchOperator")], CookieAuthenticationDefaults.AuthenticationScheme);
            await ctx.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true });
            return Results.LocalRedirect("/research");
        });
    }
}

