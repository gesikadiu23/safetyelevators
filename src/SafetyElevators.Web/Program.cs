using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;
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
builder.Services.AddSingleton<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();
builder.Services.AddScoped<AccountService>();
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
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        // A deactivated user, or one whose password or access changed, loses the session on the next request.
        o.Events.OnValidatePrincipal = async ctx =>
        {
            var accounts = ctx.HttpContext.RequestServices.GetRequiredService<AccountService>();
            if (ctx.Principal?.UserId() is not { } id || !await accounts.IsSessionValidAsync(id, ctx.Principal.FindFirstValue(SessionClaims.Stamp)))
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddCascadingAuthenticationState();
// ...and an open Blazor circuit re-checks the same every minute.
builder.Services.AddScoped<AuthenticationStateProvider, RevalidatingAuthStateProvider>();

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
    else if (cfg.GetValue<bool>("Demo:EnableDemoSignIn")) await seeder.SeedUsersAsync();

    // First CEO account for a real installation (spec 0.4: every other account is registered and then approved by the CEO).
    if (cfg["Admin:Email"] is { Length: > 0 } adminEmail && cfg["Admin:Password"] is { Length: > 0 } adminPassword)
    {
        try
        {
            var created = await scope.ServiceProvider.GetRequiredService<AccountService>()
                .EnsureAdminAsync(adminEmail, cfg["Admin:Name"] is { Length: > 0 } n ? n : "CEO", adminPassword);
            if (created) app.Logger.LogInformation("Created the CEO account {Email} from configuration.", adminEmail);
        }
        catch (WorkflowException ex)
        {
            // A weak Admin:Password must not stop the app from starting (the host would restart it in a loop).
            app.Logger.LogError("The CEO account was not created: {Error} {Details}", ex.Message, string.Join(" ", ex.Errors));
        }
    }
    if (!cfg.GetValue<bool>("Demo:EnableDemoSignIn")
        && !await db.Users.AnyAsync(u => u.Status == UserStatus.Active && u.PasswordHash != null && u.Roles.Any(r => r.Role == Role.Ceo)))
        app.Logger.LogWarning("No active CEO account can sign in. Set Admin:Email and Admin:Password (environment variables " +
                              "Admin__Email / Admin__Password) so registrations can be approved.");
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

// Sign-in with a personal account (e-mail + password). When Demo:AccessCode is set, the browser must also know the
// shared access code once (keeps a public demo URL private).
app.MapPost("/auth/login", async (HttpContext ctx, IAntiforgery antiforgery, AccountService accounts, AccessGate gate) =>
{
    // Validated here rather than by the middleware, so an expired or forged form returns to the sign-in page
    // (e.g. after a restart on a host without persistent storage) instead of an error page.
    if (!await antiforgery.IsRequestValidAsync(ctx)) return Results.Redirect("/login?error=expired");
    var form = await ctx.Request.ReadFormAsync();
    string? accessCode = form["accessCode"], returnUrl = form["returnUrl"], email = form["email"], password = form["password"];
    var back = AccessGate.IsLocalUrl(returnUrl) ? returnUrl! : "/";
    // The e-mail is not put in the URL (it would end up in browser history and proxy logs).
    string Fail(string error) => $"/login?error={error}&ReturnUrl={Uri.EscapeDataString(back)}";

    if (!gate.HasPassed(ctx))
    {
        if (!gate.CodeMatches(accessCode))
        {
            await Task.Delay(TimeSpan.FromSeconds(1)); // slow down guessing
            return Results.Redirect(Fail("code"));
        }
        gate.Grant(ctx);
    }

    var result = await accounts.SignInAsync(email ?? "", password ?? "");
    switch (result.Status)
    {
        case SignInStatus.Success:
            await SignInAsync(ctx, result.User!);
            return Results.LocalRedirect(back);
        case SignInStatus.InvalidCredentials:
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            return Results.Redirect(Fail("invalid"));
        default:
            return Results.Redirect(Fail(result.Status.ToString().ToLowerInvariant()));
    }
}).DisableAntiforgery();

// Demo sign-in: pick an active demo user without a password (behind the optional access code). Off in production.
if (cfg.GetValue<bool>("Demo:EnableDemoSignIn"))
{
    app.MapPost("/auth/demo", async (HttpContext ctx, IAntiforgery antiforgery, WorkflowService wf, AccessGate gate) =>
    {
        if (!await antiforgery.IsRequestValidAsync(ctx)) return Results.Redirect("/login?error=expired");
        var form = await ctx.Request.ReadFormAsync();
        _ = int.TryParse(form["userId"], out var userId);
        string? accessCode = form["accessCode"], returnUrl = form["returnUrl"];
        var back = AccessGate.IsLocalUrl(returnUrl) ? returnUrl! : "/";
        if (!gate.HasPassed(ctx))
        {
            if (!gate.CodeMatches(accessCode))
            {
                await Task.Delay(TimeSpan.FromSeconds(1));
                return Results.Redirect($"/login?error=code&ReturnUrl={Uri.EscapeDataString(back)}");
            }
            gate.Grant(ctx);
        }
        var u = await wf.GetUserAsync(userId);
        if (u is null || !u.IsActive) return Results.Redirect("/login?error=inactive");
        await SignInAsync(ctx, u);
        return Results.LocalRedirect(back);
    }).DisableAntiforgery();
}
app.MapGet("/auth/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/login");
});

app.MapGet("/files/{id:int}", async (int id, bool? download, HttpContext ctx, WorkflowService wf) =>
{
    // Files are only served to users who may open the document's project.
    if (ctx.User.UserId() is not { } uid || await wf.GetUserAsync(uid) is not { IsActive: true } viewer) return Results.Forbid();
    var file = await wf.OpenDocumentAsync(id, viewer);
    if (file is null) return Results.NotFound();
    var (doc, stream) = file.Value;
    var inline = download != true && (doc.ContentType.StartsWith("image/") || doc.ContentType == "application/pdf");
    return Results.File(stream, doc.ContentType, inline ? null : doc.FileName, enableRangeProcessing: true);
}).RequireAuthorization();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

static async Task SignInAsync(HttpContext ctx, AppUser u)
{
    var identity = new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, u.Id.ToString()), new Claim(ClaimTypes.Name, u.Name),
            new Claim(SessionClaims.Stamp, u.SecurityStamp),
            .. u.Roles.Select(r => new Claim(ClaimTypes.Role, r.Role.ToString()))
        ],
        CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
}
