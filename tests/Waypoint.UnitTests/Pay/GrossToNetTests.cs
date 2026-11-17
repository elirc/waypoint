using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Pay;

namespace Waypoint.UnitTests.Pay;

/// <summary>
/// Worked examples for the gross-to-net engine. Every expected figure below was calculated by hand (and re-checked
/// with an independent script) from the illustrative country data in CountryCatalog — the arithmetic is written out
/// so a reader can follow it with a calculator. If a country rate changes, these tests are supposed to fail.
/// October 2026 has 22 working days (Thu 1st … Fri 30th; the 31st is a Saturday).
/// </summary>
public sealed class GrossToNetTests
{
    private static readonly PayPeriod October2026 = new(2026, 10);
    private static readonly DateOnly LongAgo = new(2024, 1, 1);

    private static GrossToNetResult Calculate(string country, decimal annualSalary, PayPeriod period, DateOnly? start = null, DateOnly? end = null, params PayItem[] items) =>
        GrossToNetCalculator.Calculate(new GrossToNetInput(CountryCatalog.Get(country), annualSalary, period, start ?? LongAgo, end, items));

    private static decimal Line(GrossToNetResult result, PayLineCategory category, string code) =>
        result.Lines.Single(l => l.Category == category && l.Code == code).Amount.Amount;

    [Fact]
    public void Germany_full_month_worked_example()
    {
        // EUR 60,000 a year, 12 salary months.
        //   Base                60,000 / 12                                   = 5,000.00
        //   Annualised gross    5,000.00 × 12                                 = 60,000 (below every contribution cap)
        //   Pension     9.30%   60,000 × 0.093  = 5,580  → / 12               =   465.00
        //   Health      8.55%   60,000 × 0.0855 = 5,130  → / 12               =   427.50
        //   Unemployment 1.3%   60,000 × 0.013  =   780  → / 12               =    65.00
        //   Care         1.8%   60,000 × 0.018  = 1,080  → / 12               =    90.00
        //   Employee social                                                   = 1,047.50
        //   Tax base            60,000 − 12,570 social − 12,096 allowance     = 35,334
        //   Income tax          17,000 × 14% + 18,334 × 30% = 2,380 + 5,500.20 = 7,880.20 → / 12 = 656.68
        //   Net                 5,000.00 − 1,047.50 − 656.68                  = 3,295.82
        //   Employer            the same four + accident 1.2% (60.00)         = 1,107.50
        //   Total cost          5,000.00 + 1,107.50                           = 6,107.50
        var result = Calculate("DE", 60_000m, October2026);

        Assert.Equal("EUR", result.Currency);
        Assert.Equal(22, result.WorkingDays);
        Assert.Equal(22, result.PaidDays);
        Assert.False(result.IsProrated);
        Assert.Equal(5_000.00m, Line(result, PayLineCategory.Earning, GrossToNetCalculator.BaseCode));
        Assert.Equal(465.00m, Line(result, PayLineCategory.EmployeeContribution, "PENSION"));
        Assert.Equal(427.50m, Line(result, PayLineCategory.EmployeeContribution, "HEALTH"));
        Assert.Equal(65.00m, Line(result, PayLineCategory.EmployeeContribution, "UNEMP"));
        Assert.Equal(90.00m, Line(result, PayLineCategory.EmployeeContribution, "CARE"));
        Assert.Equal(60.00m, Line(result, PayLineCategory.EmployerContribution, "ACCIDENT"));
        Assert.Equal(new Money(5_000.00m, "EUR"), result.Gross);
        Assert.Equal(new Money(1_047.50m, "EUR"), result.EmployeeContributions);
        Assert.Equal(new Money(656.68m, "EUR"), result.IncomeTax);
        Assert.Equal(new Money(3_295.82m, "EUR"), result.Net);
        Assert.Equal(new Money(1_107.50m, "EUR"), result.EmployerContributions);
        Assert.Equal(new Money(6_107.50m, "EUR"), result.TotalCost);
    }

    [Fact]
    public void Japan_has_no_minor_unit_so_every_line_is_a_whole_number_of_yen()
    {
        // JPY 9,200,000 a year.
        //   Base                9,200,000 / 12 = 766,666.67                   → 766,667
        //   Annualised gross    766,667 × 12                                  = 9,200,004
        //   Pension     9.15%   capped at 7,800,000 → 713,700 → / 12          =  59,475
        //   Health      5.00%   9,200,004 × 0.05 = 460,000.2 → 460,000 → / 12 =  38,333 (38,333.33)
        //   Employment  0.55%   9,200,004 × 0.0055 = 50,600.02 → 50,600 → /12 =   4,217 (4,216.67)
        //   Income tax                                                        =  88,751
        //   Net                 766,667 − 102,025 − 88,751                    = 575,891
        var result = Calculate("JP", 9_200_000m, October2026);

        Assert.Equal(new Money(766_667m, "JPY"), result.Gross);
        Assert.Equal(59_475m, Line(result, PayLineCategory.EmployeeContribution, "PENSION"));
        Assert.Equal(38_333m, Line(result, PayLineCategory.EmployeeContribution, "HEALTH"));
        Assert.Equal(4_217m, Line(result, PayLineCategory.EmployeeContribution, "EMPLOYMENT"));
        Assert.Equal(new Money(102_025m, "JPY"), result.EmployeeContributions);
        Assert.Equal(new Money(88_751m, "JPY"), result.IncomeTax);
        Assert.Equal(new Money(575_891m, "JPY"), result.Net);
        Assert.Equal(new Money(109_348m, "JPY"), result.EmployerContributions);
        Assert.Equal(new Money(876_015m, "JPY"), result.TotalCost);
        Assert.All(result.Lines, line => Assert.Equal(decimal.Truncate(line.Amount.Amount), line.Amount.Amount));
    }

    [Fact]
    public void A_mid_month_starter_is_paid_for_the_working_days_from_the_start_date()
    {
        // Starts Monday 19 October: 19–23 and 26–30 = 10 of 22 working days.
        //   Base   60,000 × 10 / (12 × 22) = 2,272.727…  → 2,272.73
        //   The month is annualised on its own (2,272.73 × 12 = 27,272.76), so tax is low: 110.40.
        var result = Calculate("DE", 60_000m, October2026, start: new DateOnly(2026, 10, 19));

        Assert.Equal(10, result.PaidDays);
        Assert.True(result.IsProrated);
        Assert.Equal(new Money(2_272.73m, "EUR"), result.Gross);
        Assert.Equal(new Money(476.14m, "EUR"), result.EmployeeContributions);
        Assert.Equal(new Money(110.40m, "EUR"), result.IncomeTax);
        Assert.Equal(new Money(1_686.19m, "EUR"), result.Net);
        Assert.Contains("10 of 22 working days", result.Lines[0].Description);
    }

    [Fact]
    public void A_leaver_is_paid_up_to_and_including_the_last_working_day()
    {
        // Last day Friday 9 October: 1, 2, 5–9 = 7 of 22 working days → 60,000 × 7 / 264 = 1,590.909… → 1,590.91
        var result = Calculate("DE", 60_000m, October2026, end: new DateOnly(2026, 10, 9));

        Assert.Equal(7, result.PaidDays);
        Assert.Equal(new Money(1_590.91m, "EUR"), result.Gross);
        Assert.Equal(new Money(1_222.66m, "EUR"), result.Net);
        Assert.Equal(new Money(1_943.30m, "EUR"), result.TotalCost);
    }

    [Fact]
    public void Starting_on_a_weekend_at_the_end_of_the_month_pays_nothing_but_still_produces_a_payslip()
    {
        // Saturday 31 October is the only day employed: 0 working days.
        var result = Calculate("DE", 60_000m, October2026, start: new DateOnly(2026, 10, 31));

        Assert.Equal(0, result.PaidDays);
        Assert.True(result.Gross.IsZero);
        Assert.True(result.Net.IsZero);
    }

    [Theory]
    [InlineData(2026, 11, 1)] // starts the day after the period
    [InlineData(2027, 3, 15)]
    public void Someone_who_starts_after_the_period_is_not_calculated(int year, int month, int day) =>
        Assert.Equal("not_employed_in_period", Assert.Throws<DomainException>(() => Calculate("DE", 60_000m, October2026, start: new DateOnly(year, month, day))).Code);

    [Fact]
    public void Someone_who_left_before_the_period_is_not_calculated() =>
        Assert.Equal("not_employed_in_period", Assert.Throws<DomainException>(() => Calculate("DE", 60_000m, October2026, end: new DateOnly(2026, 9, 30))).Code);

    [Fact]
    public void Unpaid_leave_reduces_gross_and_therefore_tax_and_contributions()
    {
        // Two unpaid days: 5,000 × 2 / 22 = 454.545… → 454.55 off gross → 4,545.45.
        var result = Calculate("DE", 60_000m, October2026, items: new PayItem(PayItemKind.UnpaidLeaveDays, "UNPAID", "Unpaid leave 12–13 Oct", 0m, 2m, "time_off", Guid.NewGuid()));

        Assert.Equal(2m, result.UnpaidLeaveDays);
        Assert.True(result.IsProrated);
        Assert.Equal(-454.55m, Line(result, PayLineCategory.Earning, GrossToNetCalculator.UnpaidLeaveCode));
        Assert.Equal(new Money(4_545.45m, "EUR"), result.Gross);
        Assert.Equal(new Money(952.28m, "EUR"), result.EmployeeContributions);
        Assert.Equal(new Money(548.89m, "EUR"), result.IncomeTax);
        Assert.Equal(new Money(3_044.28m, "EUR"), result.Net);
    }

    [Fact]
    public void Several_unpaid_leave_lines_can_never_take_more_than_the_base_pay_even_after_rounding()
    {
        // EUR 61,000: base 5,083.33. A whole month unpaid in three requests (7 + 7 + 8 days).
        // Rounding each line on its own gives 1,617.42 + 1,617.42 + 1,848.48 = 5,083.32 — one cent of pay for a month not worked.
        // Rounding the RUNNING TOTAL gives 1,617.42, 1,617.43, 1,848.48 = 5,083.33 exactly.
        var result = Calculate("DE", 61_000m, October2026, items:
        [
            new PayItem(PayItemKind.UnpaidLeaveDays, "UNPAID", "Leave A", 0m, 7m),
            new PayItem(PayItemKind.UnpaidLeaveDays, "UNPAID", "Leave B", 0m, 7m),
            new PayItem(PayItemKind.UnpaidLeaveDays, "UNPAID", "Leave C", 0m, 8m),
        ]);

        var unpaid = result.Lines.Where(l => l.Code == GrossToNetCalculator.UnpaidLeaveCode).Select(l => l.Amount.Amount).ToArray();
        Assert.Equal(new[] { -1_617.42m, -1_617.43m, -1_848.48m }, unpaid);
        Assert.True(result.Gross.IsZero);
        Assert.True(result.Net.IsZero);
        Assert.True(result.TotalCost.IsZero);
    }

    [Fact]
    public void Unpaid_leave_is_capped_at_the_days_that_were_payable()
    {
        var result = Calculate("DE", 60_000m, October2026, items: new PayItem(PayItemKind.UnpaidLeaveDays, "UNPAID", "Long leave", 0m, 30m));

        Assert.Equal(22m, result.UnpaidLeaveDays);
        Assert.True(result.Gross.IsZero);
    }

    [Fact]
    public void A_bonus_is_taxed_a_deduction_is_taken_after_tax_and_a_reimbursement_is_never_taxed()
    {
        // Gross 5,000 + 1,000 bonus = 6,000 (annualised 72,000: health and care now hit their 66,150 cap).
        //   Social   558.00 + 471.32 + 78.00 + 99.23 = 1,206.55       Tax 908.97
        //   Net      6,000 − 1,206.55 − 908.97 − 200.00 deduction + 150.55 reimbursement = 3,835.03
        //   Cost     6,000 + 150.55 reimbursement + 1,278.55 employer = 7,429.10
        var result = Calculate("DE", 60_000m, October2026, items:
        [
            new PayItem(PayItemKind.Earning, "BONUS", "Quarterly bonus", 1_000m),
            new PayItem(PayItemKind.Deduction, "ADVANCE", "Salary advance", 200m),
            new PayItem(PayItemKind.Reimbursement, "EXPENSE", "Train tickets", 150.55m),
        ]);

        Assert.Equal(new Money(6_000.00m, "EUR"), result.Gross);
        Assert.Equal(471.32m, Line(result, PayLineCategory.EmployeeContribution, "HEALTH")); // 66,150 × 8.55% / 12
        Assert.Equal(new Money(1_206.55m, "EUR"), result.EmployeeContributions);
        Assert.Equal(new Money(908.97m, "EUR"), result.IncomeTax);
        Assert.Equal(new Money(200.00m, "EUR"), result.OtherDeductions);
        Assert.Equal(new Money(150.55m, "EUR"), result.Reimbursements);
        Assert.Equal(new Money(3_835.03m, "EUR"), result.Net);
        Assert.Equal(new Money(7_429.10m, "EUR"), result.TotalCost);

        // The reimbursement changed neither tax nor contributions: same statutory lines as a plain 6,000 gross.
        var withoutReimbursement = Calculate("DE", 60_000m, October2026, items: new PayItem(PayItemKind.Earning, "BONUS", "Quarterly bonus", 1_000m));
        Assert.Equal(withoutReimbursement.IncomeTax, result.IncomeTax);
        Assert.Equal(withoutReimbursement.EmployeeContributions, result.EmployeeContributions);
    }

    [Fact]
    public void Spain_pays_fourteen_instalments_with_the_extra_ones_in_june_and_december()
    {
        // EUR 42,000 a year in 14 instalments of 3,000.
        var may = Calculate("ES", 42_000m, new PayPeriod(2026, 5));
        var june = Calculate("ES", 42_000m, new PayPeriod(2026, 6));
        var december = Calculate("ES", 42_000m, new PayPeriod(2026, 12));

        Assert.Equal(new Money(3_000.00m, "EUR"), may.Gross);
        Assert.Equal(new Money(2_258.27m, "EUR"), may.Net);
        Assert.Equal(new Money(6_000.00m, "EUR"), june.Gross);
        Assert.Equal(3_000.00m, Line(june, PayLineCategory.Earning, GrossToNetCalculator.ExtraSalaryCode));
        Assert.Equal(new Money(4_094.86m, "EUR"), june.Net);
        Assert.Equal(june.Gross, december.Gross);

        // Twelve months of pay add up to the annual salary.
        var year = Enumerable.Range(1, 12).Sum(month => Calculate("ES", 42_000m, new PayPeriod(2026, month)).Gross.Amount);
        Assert.Equal(42_000.00m, year);
    }

    [Fact]
    public void Philippines_pays_the_thirteenth_month_in_december()
    {
        // PHP 780,000 a year in 13 instalments of 60,000.
        var november = Calculate("PH", 780_000m, new PayPeriod(2026, 11));
        var december = Calculate("PH", 780_000m, new PayPeriod(2026, 12));

        Assert.Equal(new Money(60_000.00m, "PHP"), november.Gross);
        Assert.Equal(new Money(50_031.67m, "PHP"), november.Net);
        Assert.Equal(new Money(120_000.00m, "PHP"), december.Gross);
        Assert.Equal("13th-month salary", december.Lines.Single(l => l.Code == GrossToNetCalculator.ExtraSalaryCode).Description);
        Assert.Equal(new Money(94_787.50m, "PHP"), december.Net);
    }

    [Fact]
    public void Contribution_caps_apply_to_the_annualised_salary()
    {
        // USD 300,000: Social Security stops at 176,100 → 176,100 × 6.2% = 10,918.20 → / 12 = 909.85 (not 1,550.00).
        var result = Calculate("US", 300_000m, October2026);

        Assert.Equal(909.85m, Line(result, PayLineCategory.EmployeeContribution, "SS"));
        Assert.Equal(362.50m, Line(result, PayLineCategory.EmployeeContribution, "MEDICARE")); // uncapped: 300,000 × 1.45% / 12
        Assert.Equal(3.50m, Line(result, PayLineCategory.EmployerContribution, "FUTA")); // 7,000 × 0.6% / 12
        Assert.Equal(new Money(18_398.20m, "USD"), result.Net);
    }

    [Fact]
    public void A_country_without_employee_contributions_still_adds_up()
    {
        var result = Calculate("AU", 120_000m, October2026);

        Assert.DoesNotContain(result.Lines, l => l.Category == PayLineCategory.EmployeeContribution);
        Assert.True(result.EmployeeContributions.IsZero);
        Assert.Equal(new Money(7_767.67m, "AUD"), result.Net);
        Assert.Equal(new Money(11_895.00m, "AUD"), result.TotalCost);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-50)]
    public void Amounts_of_earnings_deductions_and_reimbursements_must_be_positive(int amount)
    {
        foreach (var kind in new[] { PayItemKind.Earning, PayItemKind.Deduction, PayItemKind.Reimbursement })
        {
            var exception = Assert.Throws<DomainException>(() => Calculate("DE", 60_000m, October2026, items: new PayItem(kind, "X", "Bad item", amount)));
            Assert.Equal("invalid_pay_item", exception.Code);
        }
    }

    [Fact]
    public void Negative_unpaid_days_and_a_non_positive_salary_are_rejected()
    {
        Assert.Equal("invalid_pay_item", Assert.Throws<DomainException>(() => Calculate("DE", 60_000m, October2026, items: new PayItem(PayItemKind.UnpaidLeaveDays, "U", "Leave", 0m, -1m))).Code);
        Assert.Equal("invalid_salary", Assert.Throws<DomainException>(() => Calculate("DE", 0m, October2026)).Code);
    }

    [Fact]
    public void Deductions_larger_than_pay_produce_negative_net_which_the_run_refuses_to_submit()
    {
        var result = Calculate("DE", 60_000m, October2026, items: new PayItem(PayItemKind.Deduction, "ADVANCE", "Large advance", 4_000m));

        Assert.True(result.Net.Amount < 0m); // the engine reports it; PayrollRun.Submit blocks it (see PayrollRunTests)
    }

    public static TheoryData<string, int> EveryCountryAndSalary()
    {
        var data = new TheoryData<string, int>();
        foreach (var country in CountryCatalog.All)
        {
            foreach (var multiplier in new[] { 1, 3, 12 })
            {
                data.Add(country.Code, multiplier);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EveryCountryAndSalary))]
    public void For_every_country_the_payslip_adds_up_and_every_amount_fits_the_currency(string countryCode, int multiplier)
    {
        var country = CountryCatalog.Get(countryCode);
        // A salary with an awkward remainder, scaled to the currency (roughly 30k, 90k, 360k USD-equivalents).
        var annual = decimal.Round(31_337.77m * multiplier / (ReferenceFxRates.Find(country.Currency, "USD") ?? 1m), Currencies.DecimalPlaces(country.Currency));
        var items = new[]
        {
            new PayItem(PayItemKind.UnpaidLeaveDays, "UNPAID", "Leave", 0m, 1.5m),
            new PayItem(PayItemKind.Earning, "BONUS", "Bonus", annual / 37m),
            new PayItem(PayItemKind.Deduction, "DED", "Deduction", annual / 913m),
            new PayItem(PayItemKind.Reimbursement, "EXP", "Expense", annual / 777m),
        };

        foreach (var month in new[] { 2, 6, 12 })
        {
            var input = new GrossToNetInput(country, annual, new PayPeriod(2026, month), new DateOnly(2026, month, 3), null, items);
            var result = GrossToNetCalculator.Calculate(input);

            Money Sum(PayLineCategory category) => Money.Sum(result.Lines.Where(l => l.Category == category).Select(l => l.Amount), country.Currency);
            Assert.Equal(result.Gross, Sum(PayLineCategory.Earning));
            Assert.Equal(result.EmployeeContributions, Sum(PayLineCategory.EmployeeContribution));
            Assert.Equal(result.IncomeTax, Sum(PayLineCategory.IncomeTax));
            Assert.Equal(result.OtherDeductions, Sum(PayLineCategory.Deduction));
            Assert.Equal(result.Reimbursements, Sum(PayLineCategory.Reimbursement));
            Assert.Equal(result.EmployerContributions, Sum(PayLineCategory.EmployerContribution));
            Assert.Equal(result.Net, result.Gross - result.EmployeeContributions - result.IncomeTax - result.OtherDeductions + result.Reimbursements);
            Assert.Equal(result.TotalCost, result.Gross + result.Reimbursements + result.EmployerContributions);
            Assert.All(result.Lines, line =>
            {
                Assert.Equal(country.Currency, line.Amount.Currency);
                Assert.Equal(line.Amount.Rounded(), line.Amount); // nothing finer than the minor unit ever reaches a payslip
            });
            Assert.True(result.Gross.Amount >= 0m);
            Assert.True(result.IncomeTax.Amount >= 0m);

            // Deterministic: the same input gives the same lines, in the same order.
            Assert.Equal(result.Lines, GrossToNetCalculator.Calculate(input).Lines);
        }
    }
}
