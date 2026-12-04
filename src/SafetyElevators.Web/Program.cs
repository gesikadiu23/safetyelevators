using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Services;
using SafetyElevators.Web.Components;
using SafetyElevators.Web.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var cfg = builder.Configuration;

// Hosts such as Render tell the app which port to listen on through PORT.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

// Everything the app writes (SQLite database, uploaded files, cookie-signing keys) lives under one data folder,
// so a single persistent disk can be mounted there in production.
var dataDir = Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, cfg["Storage:DataPath"] ?? "App_Data"));
Directory.CreateDirectory(dataDir);
var csb = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(cfg.GetConnectionString("Default") ?? "Data Source=safety-elevators.db");
if (!Path.IsPathRooted(csb.DataSource)) csb.DataSource = Path.Combine(dataDir, csb.DataSource);
var connection = csb.ToString();
var uploads = Path.Combine(dataDir, "uploads");

builder.Services.AddDataProtection()
    .SetApplicationName("SafetyElevators")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")));
builder.Services.AddSingleton<AccessGate>();

builder.Services.AddDbContextFactory<AppDbContext>(o => o.UseSqlite(connection, s => s.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(cfg.GetSection("Workflow").Get<WorkflowSettings>() ?? new WorkflowSettings());
builder.Services.AddSingleton<IFileStore>(new LocalFileStore(uploads));
builder.Services.AddScoped<WorkflowService>();
builder.Services.AddScoped<CustomerService>();
builder.Services.AddScoped<ReportService>();
builder.Services.AddScoped<DemoSeeder>();
builder.Services.AddScoped<AppEvents>();
builder.Services.AddHostedService<AlertBackgroundService>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/login";
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddHubOptions(o => o.MaximumReceiveMessageSize = 1024 * 1024);

var app = builder.Build();

// Database + demo data
using (var scope = app.Services.CreateScope())
{
    var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();
    var seeder = scope.ServiceProvider.GetRequiredService<DemoSeeder>();
    if (cfg.GetValue<bool>("Demo:SeedDemoData")) await seeder.SeedAsync();
    else await seeder.SeedUsersAsync();
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapGet("/healthz", () => Results.Text("ok"));

// Demo sign-in: pick a user, no password (behind the optional access code).
// Replace with your identity provider (e.g. Entra ID) for production.
if (cfg.GetValue<bool>("Demo:EnableDemoSignIn"))
{
    app.MapPost("/auth/login", async (HttpContext ctx, IAntiforgery antiforgery, WorkflowService wf, AccessGate gate) =>
    {
        // Validated here rather than by the middleware, so an expired or forged form returns to the sign-in page
        // (e.g. after a restart on a host without persistent storage) instead of an error page.
        if (!await antiforgery.IsRequestValidAsync(ctx)) return Results.Redirect("/login?error=expired");
        var form = await ctx.Request.ReadFormAsync();
        _ = int.TryParse(form["userId"], out var userId);
        string? accessCode = form["accessCode"], returnUrl = form["returnUrl"];

        var back = AccessGate.IsLocalUrl(returnUrl) ? returnUrl! : "/";
        if (!gate.HasPassed(ctx))
        {
            if (!gate.CodeMatches(accessCode))
            {
                await Task.Delay(TimeSpan.FromSeconds(1)); // slow down guessing
                return Results.Redirect($"/login?error=code&ReturnUrl={Uri.EscapeDataString(back)}");
            }
            gate.Grant(ctx);
        }

        var u = await wf.GetUserAsync(userId);
        if (u is null) return Results.Redirect("/login");
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, u.Id.ToString()), new Claim(ClaimTypes.Name, u.Name), new Claim(ClaimTypes.Role, u.Role.ToString())],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Results.LocalRedirect(back);
    }).DisableAntiforgery();
}
app.MapGet("/auth/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
});

app.MapGet("/files/{id:int}", async (int id, bool? download, WorkflowService wf) =>
{
    var file = await wf.OpenDocumentAsync(id);
    if (file is null) return Results.NotFound();
    var (doc, stream) = file.Value;
    var inline = download != true && (doc.ContentType.StartsWith("image/") || doc.ContentType == "application/pdf");
    return Results.File(stream, doc.ContentType, inline ? null : doc.FileName, enableRangeProcessing: true);
}).RequireAuthorization();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
