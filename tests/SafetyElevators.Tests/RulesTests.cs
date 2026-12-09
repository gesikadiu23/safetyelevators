using SafetyElevators.Core.Domain;
using SafetyElevators.Core.Services;

namespace SafetyElevators.Tests;

public class PriceBuilderTests
{
    [Fact]
    public void Spec_example_36000_cost_at_25_percent_sells_for_48000()
    {
        var p = new PriceSheet { HyundaiPrice = 28000, Freight = 1800, Customs = 1200, Installation = 4000, OtherDirectCosts = 1000, MarginPct = 25 };
        Assert.Equal(36000m, PriceCalculator.TotalCost(p));
        Assert.Equal(48000m, PriceCalculator.SellingPrice(p));
        Assert.Equal(25m, PriceCalculator.MarginPct(36000, 48000));
    }

    [Theory]
    [InlineData(48000, 36000)]   // 25 %
    [InlineData(60000, 36000)]   // 40 %
    [InlineData(40000, 36000)]   // 10 %
    public void The_ceo_approves_every_price_whatever_the_margin(decimal selling, decimal cost) =>
        Assert.Equal(Role.Ceo, PriceCalculator.RequiredApprover(selling, cost));

    [Fact]
    public void A_price_the_ceo_already_approved_needs_no_second_approval_on_unchanged_costs()
    {
        Assert.Null(PriceCalculator.RequiredApprover(44000.40m, 36000m, approvedPrice: 44000m, approvedCostBasis: 36000m, lines: 2));
        Assert.Equal(Role.Ceo, PriceCalculator.RequiredApprover(44000m, 36500m, approvedPrice: 44000m, approvedCostBasis: 36000m));   // cost changed
        Assert.Equal(Role.Ceo, PriceCalculator.RequiredApprover(45000m, 36000m, approvedPrice: 44000m, approvedCostBasis: 36000m));   // different price
    }

    [Fact]
    public void Working_days_skip_weekends()
    {
        var friday = new DateOnly(2026, 12, 4);
        Assert.Equal(new DateOnly(2026, 12, 9), WorkingDays.Add(friday, 3));
    }
}

public class CustomerDuplicateTests
{
    [Theory]
    [InlineData("ABC Development sh.p.k.", "abcdevelopment")]
    [InlineData("ABC DEVELOPMENT SHPK", "abcdevelopment")]
    [InlineData("A.B.C. Development Sh.A.", "abcdevelopment")]
    [InlineData("Ndërtimi Shkodër sh.p.k", "ndertimishkoder")]
    public void Names_are_normalised(string input, string expected) => Assert.Equal(expected, CustomerService.NormalizeName(input));

    [Fact]
    public async Task Same_NIPT_in_another_format_is_blocked_and_names_the_other_agent()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.NewCustomerAsync("ABC Development sh.p.k.", "L91234567A");

        var ex = await Assert.ThrowsAsync<DuplicateCustomerException>(() => h.Customers.CreateAsync(h.OtherSales, new Customer
        {
            CompanyName = "Totally Different Name", RegistrationNo = "l 9123-4567 a", Address = "x", ContactPerson = "x", ContactPosition = "x",
            Phone = "123", Email = "a@b.example", LeadSource = "x", ResponsibleAgentId = h.OtherSales
        }));
        Assert.Contains(ex.Matches, m => m.Strength == DuplicateStrength.Certain && m.Reason.Contains("NIPT") && m.ResponsibleAgent == "Arben Hoxha");
    }

    [Fact]
    public async Task Same_name_with_different_legal_suffix_is_blocked()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.NewCustomerAsync("ABC Development sh.p.k.", "L91234567A");
        await Assert.ThrowsAsync<DuplicateCustomerException>(() => h.NewCustomerAsync("ABC DEVELOPMENT SHA", "K00000001Z"));
    }

    [Fact]
    public async Task Possible_duplicate_needs_explicit_confirmation()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.NewCustomerAsync("Riviera Residences", "L82345678B");
        var candidate = new Customer
        {
            CompanyName = "Riviera Residences Vlora Branch", RegistrationNo = "L00000000Q", Address = "x", ContactPerson = "x", ContactPosition = "x",
            Phone = "1", Email = "x@y.example", LeadSource = "x", ResponsibleAgentId = h.OtherSales
        };
        await Assert.ThrowsAsync<DuplicateCustomerException>(() => h.Customers.CreateAsync(h.OtherSales, candidate));
        var created = await h.Customers.CreateAsync(h.OtherSales, candidate, confirmedNotDuplicate: true);
        Assert.True(created.Id > 0);
    }
}
