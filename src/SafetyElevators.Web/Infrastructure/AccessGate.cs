using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace SafetyElevators.Web.Infrastructure;

/// <summary>
/// Optional shared access code in front of the demo sign-in, for when the app runs on a public URL.
/// Set <c>Demo:AccessCode</c> (env <c>Demo__AccessCode</c>) to enable it. A browser that entered the right code
/// gets a signed cookie and is not asked again for 30 days, so switching between demo users stays one click.
/// </summary>
public sealed class AccessGate
{
    private const string CookieName = "se_access";
    private const string Granted = "granted";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);

    private readonly string? _code;
    private readonly ITimeLimitedDataProtector _protector;

    public AccessGate(IConfiguration cfg, IDataProtectionProvider dp)
    {
        _code = cfg["Demo:AccessCode"] is { Length: > 0 } c ? c.Trim() : null;
        _protector = dp.CreateProtector("SafetyElevators.AccessGate").ToTimeLimitedDataProtector();
    }

    public bool Enabled => _code is not null;

    public bool HasPassed(HttpContext ctx)
    {
        if (_code is null) return true;
        if (ctx.Request.Cookies[CookieName] is not { } value) return false;
        try { return _protector.Unprotect(value) == Granted; }
        catch (CryptographicException) { return false; }
    }

    public bool CodeMatches(string? attempt) =>
        _code is not null && attempt is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(_code), Encoding.UTF8.GetBytes(attempt.Trim()));

    public void Grant(HttpContext ctx) => ctx.Response.Cookies.Append(CookieName, _protector.Protect(Granted, Lifetime), new CookieOptions
    {
        HttpOnly = true,
        Secure = ctx.Request.IsHttps,
        SameSite = SameSiteMode.Lax,
        MaxAge = Lifetime,
        IsEssential = true
    });

    /// <summary>Only redirect back to paths on this site (no open redirects).</summary>
    public static bool IsLocalUrl(string? url) =>
        !string.IsNullOrEmpty(url) && url[0] == '/' && (url.Length == 1 || (url[1] != '/' && url[1] != '\\'));
}
