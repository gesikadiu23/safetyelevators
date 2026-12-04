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
    [InlineData(25, null)]
    [InlineData(30, null)]
    [InlineData(22, Role.CommercialManager)]
    [InlineData(20, Role.CommercialManager)]
    [InlineData(18, Role.Ceo)]
    public void Approval_levels_follow_the_margin(decimal margin, Role? expected) =>
        Assert.Equal(expected, PriceCalculator.RequiredApprover(margin, new WorkflowSettings()));

    [Fact]
    public void A_margin_already_approved_needs_no_second_approval() =>
        Assert.Null(PriceCalculator.RequiredApprover(18m, new WorkflowSettings(), alreadyApprovedMinMargin: 18m));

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
