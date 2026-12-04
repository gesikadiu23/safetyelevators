using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using SafetyElevators.Core.Domain;
using SafetyElevators.Core.Services;

namespace SafetyElevators.Web.Infrastructure;

/// <summary>Stores uploaded files on the local disk under a configurable folder.</summary>
public class LocalFileStore(string root) : IFileStore
{
    public async Task<string> SaveAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        var safe = string.Concat(Path.GetFileName(fileName).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var relative = Path.Combine(DateTime.UtcNow.ToString("yyyy-MM"), $"{Guid.NewGuid():N}_{safe}");
        var full = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await using var fs = File.Create(full);
        await content.CopyToAsync(fs, ct);
        return relative.Replace('\\', '/');
    }

    public Stream OpenRead(string storagePath)
    {
        var full = Path.GetFullPath(Path.Combine(root, storagePath));
        if (!full.StartsWith(Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException();
        return File.OpenRead(full);
    }
}

/// <summary>Runs the overdue / escalation / near-completion checks every hour.</summary>
public class AlertBackgroundService(IServiceProvider services, ILogger<AlertBackgroundService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var scope = services.CreateScope();
                var n = await scope.ServiceProvider.GetRequiredService<WorkflowService>().RunAlertsAsync();
                if (n > 0) log.LogInformation("Workflow alerts raised: {Count}", n);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Alert run failed");
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}

/// <summary>Tells the layout to refresh its counters after an action anywhere in the circuit.</summary>
public class AppEvents
{
    public event Action? Changed;
    public void RaiseChanged() => Changed?.Invoke();
}

public static class Uploads
{
    public const long MaxBytes = 25 * 1024 * 1024;

    public static FileUpload ToUpload(this IBrowserFile f) =>
        new(f.Name, f.ContentType, f.Size, () => f.OpenReadStream(MaxBytes));

    public static int? UserId(this ClaimsPrincipal p) =>
        int.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public static async Task<AppUser?> CurrentUserAsync(this AuthenticationStateProvider auth, WorkflowService wf)
    {
        var state = await auth.GetAuthenticationStateAsync();
        return state.User.UserId() is { } id ? await wf.GetUserAsync(id) : null;
    }
}
