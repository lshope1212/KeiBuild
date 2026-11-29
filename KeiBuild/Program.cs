using KeiBuild.Catalog;
using KeiBuild.Components;
using KeiBuild.ResearchAdmin;
using Microsoft.AspNetCore.Authentication.Cookies;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.Cookie.Name = "KeiBuild.LocalOperator";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.ExpireTimeSpan = TimeSpan.FromDays(14);
    o.LoginPath = "/research/access";
});
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddSingleton<LocalOperator>();
builder.Services.AddSingleton<IWorkerLauncher, WindowsWorkerLauncher>();
builder.Services.AddSingleton<ResearchManager>();
builder.Services.AddSingleton<CatalogStore>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();

app.UseAuthentication();
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path;
    if (path.StartsWithSegments("/research") || path.StartsWithSegments("/_blazor") ||
        ctx.GetEndpoint()?.Metadata.GetMetadata<Microsoft.AspNetCore.Components.Endpoints.ComponentTypeMetadata>()?.Type == typeof(KeiBuild.Components.Pages.ResearchDashboard))
    {
        var op = ctx.RequestServices.GetRequiredService<LocalOperator>();
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["Referrer-Policy"] = "same-origin";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        if (!op.Enabled || !LocalOperator.Local(ctx)) { ctx.Response.StatusCode = 403; return; }
        if (!ctx.User.IsInRole("ResearchOperator") && !path.Equals("/research/access") && !path.Equals("/research/pair"))
        {
            if (path.StartsWithSegments("/research") && HttpMethods.IsGet(ctx.Request.Method)) ctx.Response.Redirect("/research/access");
            else ctx.Response.StatusCode = 403;
            return;
        }
    }
    await next();
});
app.UseAuthorization();
app.UseAntiforgery();
LocalOperator.Map(app);

app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
