using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

public enum DuplicateStrength { Possible, Certain }

public record DuplicateMatch(int CustomerId, string CompanyName, string ResponsibleAgent, string Reason, DuplicateStrength Strength);

public class DuplicateCustomerException(IReadOnlyList<DuplicateMatch> matches)
    : WorkflowException("This customer appears to be registered already.", matches.Select(m => $"{m.CompanyName} — {m.Reason} (agent: {m.ResponsibleAgent})").ToList())
{
    public IReadOnlyList<DuplicateMatch> Matches { get; } = matches;
}

public partial class CustomerService(IDbContextFactory<AppDbContext> dbf, TimeProvider clock)
{
    private static readonly string[] LegalSuffixes =
        ["shpk", "sha", "sh p k", "sh a", "ltd", "llc", "inc", "gmbh", "srl", "spa", "sa", "doo", "ag", "plc", "co", "company", "group"];

    public static string NormalizeName(string name)
    {
        var s = name.ToLowerInvariant().Normalize(System.Text.NormalizationForm.FormD);
        s = new string(s.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
        s = NonAlnum().Replace(s, " ").Trim();
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var suffix in LegalSuffixes)
            {
                if (s.EndsWith(" " + suffix))
                {
                    s = s[..^(suffix.Length + 1)].TrimEnd();
                    changed = true;
                }
            }
        }
        return Spaces().Replace(s, "");
    }

    public static string NormalizeRegistration(string reg) => NonAlnum().Replace(reg.ToUpperInvariant(), "");

    public static string? WebsiteHost(string? website)
    {
        if (string.IsNullOrWhiteSpace(website)) return null;
        var w = website.Trim().ToLowerInvariant();
        if (!w.Contains("://")) w = "http://" + w;
        return Uri.TryCreate(w, UriKind.Absolute, out var u) ? u.Host.Replace("www.", "") : null;
    }

    public static string PhoneDigits(string? phone) => new((phone ?? "").Where(char.IsDigit).ToArray());

    public async Task<List<DuplicateMatch>> FindDuplicatesAsync(Customer candidate, int? excludeId = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var all = await db.Customers.Include(c => c.ResponsibleAgent).Where(c => c.Id != excludeId).ToListAsync();

        var name = NormalizeName(candidate.CompanyName);
        var reg = NormalizeRegistration(candidate.RegistrationNo);
        var host = WebsiteHost(candidate.Website);
        var email = candidate.Email.Trim().ToLowerInvariant();
        var phone = PhoneDigits(candidate.Phone);
        var phoneTail = phone.Length >= 8 ? phone[^8..] : null;

        var matches = new List<DuplicateMatch>();
        foreach (var c in all)
        {
            var agent = c.ResponsibleAgent?.Name ?? "?";
            void Add(string reason, DuplicateStrength s) => matches.Add(new(c.Id, c.CompanyName, agent, reason, s));

            if (reg.Length > 0 && c.NormalizedRegistrationNo == reg) Add("same NIPT / registration no.", DuplicateStrength.Certain);
            else if (name.Length > 0 && c.NormalizedName == name) Add("same company name", DuplicateStrength.Certain);
            else if (host is not null && WebsiteHost(c.Website) == host) Add($"same website ({host})", DuplicateStrength.Certain);
            else if (email.Length > 0 && c.Email.Trim().ToLowerInvariant() == email) Add("same contact email", DuplicateStrength.Possible);
            else if (phoneTail is not null && PhoneDigits(c.Phone).EndsWith(phoneTail)) Add("same telephone", DuplicateStrength.Possible);
            else if (name.Length >= 5 && (c.NormalizedName.Contains(name) || name.Contains(c.NormalizedName)) && c.NormalizedName.Length >= 5)
                Add("similar company name", DuplicateStrength.Possible);
        }
        return matches.OrderByDescending(m => m.Strength).ToList();
    }

    public static List<string> Validate(Customer c)
    {
        var errors = new List<string>();
        void Req(string? v, string label) { if (string.IsNullOrWhiteSpace(v)) errors.Add($"{label} is required."); }
        Req(c.CompanyName, "Company name");
        Req(c.RegistrationNo, "NIPT / Registration No.");
        Req(c.Address, "Address");
        Req(c.ContactPerson, "Contact person");
        Req(c.ContactPosition, "Contact person's position");
        Req(c.Phone, "Telephone");
        Req(c.Email, "Email");
        Req(c.LeadSource, "Lead source");
        if (c.ResponsibleAgentId == 0) errors.Add("Responsible Sales Agent is required.");
        if (!string.IsNullOrWhiteSpace(c.Email) && !c.Email.Contains('@')) errors.Add("Email is not valid.");
        return errors;
    }

    /// <summary>Registers a customer. Certain duplicates are always blocked; possible ones need explicit confirmation.</summary>
    public async Task<Customer> CreateAsync(int actorId, Customer input, bool confirmedNotDuplicate = false)
    {
        var errors = Validate(input);
        if (errors.Count > 0) throw new WorkflowException("Customer is incomplete.", errors);

        var dups = await FindDuplicatesAsync(input);
        if (dups.Any(d => d.Strength == DuplicateStrength.Certain) || (dups.Count > 0 && !confirmedNotDuplicate))
            throw new DuplicateCustomerException(dups);

        await using var db = await dbf.CreateDbContextAsync();
        var c = new Customer();
        Copy(input, c);
        c.CreatedAt = clock.GetUtcNow().UtcDateTime;
        c.CreatedById = actorId;
        db.Customers.Add(c);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Two agents saving at the same moment: the unique indexes are the last line of defence.
            throw new DuplicateCustomerException(await FindDuplicatesAsync(input));
        }
        return c;
    }

    public async Task UpdateAsync(int actorId, Customer input)
    {
        var errors = Validate(input);
        if (errors.Count > 0) throw new WorkflowException("Customer is incomplete.", errors);
        var dups = await FindDuplicatesAsync(input, input.Id);
        if (dups.Any(d => d.Strength == DuplicateStrength.Certain)) throw new DuplicateCustomerException(dups);

        await using var db = await dbf.CreateDbContextAsync();
        var c = await db.Customers.FindAsync(input.Id) ?? throw new WorkflowException("Customer not found.");
        Copy(input, c);
        await db.SaveChangesAsync();
    }

    private static void Copy(Customer from, Customer to)
    {
        to.CompanyName = from.CompanyName.Trim();
        to.RegistrationNo = from.RegistrationNo.Trim();
        to.Address = from.Address.Trim();
        to.Website = from.Website?.Trim();
        to.ContactPerson = from.ContactPerson.Trim();
        to.ContactPosition = from.ContactPosition.Trim();
        to.Phone = from.Phone.Trim();
        to.Email = from.Email.Trim();
        to.LeadSource = from.LeadSource.Trim();
        to.ResponsibleAgentId = from.ResponsibleAgentId;
        to.Notes = from.Notes;
        to.NormalizedName = NormalizeName(to.CompanyName);
        to.NormalizedRegistrationNo = NormalizeRegistration(to.RegistrationNo);
    }

    public async Task<List<Customer>> SearchAsync(string? term)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Customers.Include(c => c.ResponsibleAgent).Include(c => c.Projects).AsQueryable();
        if (!string.IsNullOrWhiteSpace(term))
        {
            var t = term.Trim().ToLower();
            q = q.Where(c => c.CompanyName.ToLower().Contains(t) || c.RegistrationNo.ToLower().Contains(t) || c.ContactPerson.ToLower().Contains(t));
        }
        return await q.OrderBy(c => c.CompanyName).ToListAsync();
    }

    public async Task<Customer?> GetAsync(int id)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Customers.Include(c => c.ResponsibleAgent).Include(c => c.Projects).ThenInclude(p => p.SalesAgent)
            .FirstOrDefaultAsync(c => c.Id == id);
    }

    [GeneratedRegex("[^a-z0-9A-Z]+")] private static partial Regex NonAlnum();
    [GeneratedRegex("\\s+")] private static partial Regex Spaces();
}
