using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

// Application services behind the payroll use cases. They do NOT authorize — the use case that calls them does —
// which is also what lets the demo seeder (no signed-in user) drive the same code paths as the UI.

/// <summary>One input as collected from a provider, already converted to the run's currency.</summary>
public sealed record CollectedInput(string ProviderKey, PayrollInput Original, Money Amount, decimal FxRate);

/// <summary>
/// Talks to every registered <see cref="IPayrollInputProvider"/> (time off, expenses, benefits live in other modules;
/// payroll only ever sees this interface).
/// </summary>
public sealed class PayrollInputCollector(IEnumerable<IPayrollInputProvider> providers, FxRateLookup fx) : IScoped
{
    private readonly IReadOnlyList<IPayrollInputProvider> _providers =
        providers.OrderBy(p => KeyOf(p), StringComparer.Ordinal).ToList();

    public static string KeyOf(IPayrollInputProvider provider) => provider.GetType().FullName ?? provider.GetType().Name;

    public async Task<IReadOnlyList<CollectedInput>> CollectAsync(PayrollRun run, IReadOnlyCollection<Guid> workerIds, DateOnly fxDate, CancellationToken ct)
    {
        var collected = new List<CollectedInput>();
        if (workerIds.Count == 0)
        {
            return collected;
        }

        var onRun = workerIds.ToHashSet();
        var quotes = new Dictionary<string, FxQuote>(StringComparer.Ordinal);
        foreach (var provider in _providers)
        {
            // Sequential on purpose: providers share this request's DbContext.
            var inputs = await provider.GetInputsAsync(workerIds, run.PeriodStart, run.PeriodEnd, ct);
            foreach (var input in inputs.Where(i => onRun.Contains(i.WorkerId)))
            {
                if (input.Kind == PayrollInputKind.UnpaidLeaveDays)
                {
                    collected.Add(new CollectedInput(KeyOf(provider), input, Money.Zero(run.Currency), 1m));
                    continue;
                }

                // An expense claimed in USD by an employee paid in EUR: convert explicitly, keep the rate.
                var currency = input.Amount.Currency ?? run.Currency;
                if (!quotes.TryGetValue(currency, out var quote))
                {
                    quotes[currency] = quote = await fx.GetAsync(currency, run.Currency, fxDate, ct);
                }

                collected.Add(new CollectedInput(KeyOf(provider), input, quote.Convert(new Money(input.Amount.Amount, currency)), quote.Rate));
            }
        }

        return collected;
    }

    /// <summary>
    /// Before a run is submitted or approved: every input the payslips were calculated from must still be offered
    /// by its provider, unchanged. (A leave request cancelled or an expense un-approved after calculation would
    /// otherwise be paid anyway.) Inputs that appeared since are fine — they are simply not on this run.
    /// </summary>
    public async Task EnsureSnapshotStillValidAsync(PayrollRun run, IReadOnlyList<PayrollRunInput> snapshot, CancellationToken ct)
    {
        if (snapshot.Count == 0)
        {
            return;
        }

        var workerIds = snapshot.Select(i => i.WorkerId).Distinct().ToList();
        var current = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in _providers)
        {
            foreach (var input in await provider.GetInputsAsync(workerIds, run.PeriodStart, run.PeriodEnd, ct))
            {
                current.Add(Fingerprint(input.WorkerId, MapKind(input.Kind), input.SourceType, input.SourceId, input.Kind == PayrollInputKind.UnpaidLeaveDays ? 0m : input.Amount.Amount, input.Quantity));
            }
        }

        var gone = snapshot.FirstOrDefault(i => !current.Contains(Fingerprint(i.WorkerId, i.Kind, i.SourceType, i.SourceId, i.Kind == PayItemKind.UnpaidLeaveDays ? 0m : i.OriginalAmount.Amount, i.Quantity)));
        if (gone is not null)
        {
            throw new ConflictException($"An input changed after this run was calculated (“{gone.Description}”). Recalculate the run before continuing.");
        }
    }

    /// <summary>At approval: tells each provider which of ITS inputs were paid, inside the approval transaction.</summary>
    public async Task MarkIncludedAsync(PayrollRun run, IReadOnlyList<PayrollRunInput> snapshot, CancellationToken ct)
    {
        if (snapshot.Count == 0)
        {
            return;
        }

        var known = _providers.Select(KeyOf).ToHashSet(StringComparer.Ordinal);
        foreach (var provider in _providers)
        {
            var key = KeyOf(provider);
            // Inputs whose provider can no longer be identified (a renamed class) are offered to every provider:
            // a provider ignores source types it does not own, and an unmarked input would be paid again next month.
            var mine = snapshot.Where(i => i.ProviderKey == key || !known.Contains(i.ProviderKey))
                .Select(i => new PayrollInput(i.WorkerId, MapKind(i.Kind), i.Code, i.Description, i.OriginalAmount, i.Quantity, i.SourceType, i.SourceId))
                .ToList();
            if (mine.Count > 0)
            {
                await provider.MarkIncludedAsync(mine, run.Id, ct);
            }
        }
    }

    public static PayItemKind MapKind(PayrollInputKind kind) => kind switch
    {
        PayrollInputKind.Earning => PayItemKind.Earning,
        PayrollInputKind.Reimbursement => PayItemKind.Reimbursement,
        PayrollInputKind.Deduction => PayItemKind.Deduction,
        PayrollInputKind.UnpaidLeaveDays => PayItemKind.UnpaidLeaveDays,
        _ => throw new DomainException("unknown_input_kind", $"Unknown payroll input kind '{kind}'."),
    };

    public static PayrollInputKind MapKind(PayItemKind kind) => kind switch
    {
        PayItemKind.Earning => PayrollInputKind.Earning,
        PayItemKind.Reimbursement => PayrollInputKind.Reimbursement,
        PayItemKind.Deduction => PayrollInputKind.Deduction,
        _ => PayrollInputKind.UnpaidLeaveDays,
    };

    private static string Fingerprint(Guid workerId, PayItemKind kind, string sourceType, Guid sourceId, decimal amount, decimal quantity) =>
        FormattableString.Invariant($"{workerId:N}|{kind}|{sourceType}|{sourceId:N}|{amount:0.####}|{quantity:0.####}");
}

public sealed record PayrollCalculationOutcome(int EmployeeCount, IReadOnlyList<string> Warnings);

/// <summary>
/// (Re)builds the working payslips of a run: eligible employees × (manual adjustments + provider inputs) → the
/// pure gross-to-net engine → payslip rows. Replaces any previous working copy; refuses to touch a final run.
/// </summary>
public sealed class PayrollCalculation(IAppDb db, PayrollInputCollector collector) : IScoped
{
    public async Task<PayrollCalculationOutcome> CalculateAsync(PayrollRun run, DateOnly today, DateTimeOffset now, CancellationToken ct)
    {
        Guard.Against(run.IsFinal, "run_final", "An approved payroll run cannot be recalculated. Add a correction to the next run instead.");
        var country = CountryCatalog.Get(run.CountryCode);
        var workers = await LoadEligibleWorkersAsync(db, run, ct);
        var workerIds = workers.Select(w => w.Id).ToList();

        // Throw the previous working copy away. (Tracked deletes: the Version token of each row still applies.)
        var oldPayslips = await db.Set<Payslip>().Where(p => p.PayrollRunId == run.Id).ToListAsync(ct);
        oldPayslips.ForEach(p => p.EnsureReplaceable());
        var oldPayslipIds = oldPayslips.Select(p => p.Id).ToList();
        db.Set<PayslipLine>().RemoveRange(await db.Set<PayslipLine>().Where(l => oldPayslipIds.Contains(l.PayslipId)).ToListAsync(ct));
        db.Set<Payslip>().RemoveRange(oldPayslips);
        db.Set<PayrollRunInput>().RemoveRange(await db.Set<PayrollRunInput>().Where(i => i.PayrollRunId == run.Id).ToListAsync(ct));

        var adjustments = await db.Set<PayrollAdjustment>().Where(a => a.PayrollRunId == run.Id).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);
        var collected = await collector.CollectAsync(run, workerIds, today, ct);
        var warnings = new List<string>();
        var onRun = workerIds.ToHashSet();
        foreach (var orphan in adjustments.Where(a => !onRun.Contains(a.WorkerId)))
        {
            warnings.Add($"The adjustment “{orphan.Description}” was ignored: that person is not paid in this run.");
        }

        var zero = Money.Zero(run.Currency);
        Money gross = zero, net = zero, employer = zero, cost = zero;
        foreach (var worker in workers)
        {
            var items = adjustments.Where(a => a.WorkerId == worker.Id).Select(a => a.ToPayItem()).ToList();
            foreach (var input in collected.Where(c => c.Original.WorkerId == worker.Id))
            {
                var description = input.Original.Amount.Currency is { } original && original != run.Currency && input.Original.Kind != PayrollInputKind.UnpaidLeaveDays
                    ? FormattableString.Invariant($"{input.Original.Description} ({input.Original.Amount} at {input.FxRate:0.########})")
                    : input.Original.Description;
                var snapshot = PayrollRunInput.Create(run, worker.Id, PayrollInputCollector.MapKind(input.Original.Kind), input.Original.Code, Truncate(description, 200),
                    input.Original.Kind == PayrollInputKind.UnpaidLeaveDays ? Money.Zero(run.Currency) : input.Original.Amount,
                    input.Amount, input.FxRate, input.Original.Quantity, input.Original.SourceType, input.Original.SourceId, input.ProviderKey);
                db.Set<PayrollRunInput>().Add(snapshot);
                items.Add(snapshot.ToPayItem());
            }

            var result = GrossToNetCalculator.Calculate(new GrossToNetInput(country, worker.Compensation.Amount, run.Period, worker.StartDate!.Value, worker.EndDate, items));
            var (payslip, lines) = Payslip.FromCalculation(run, worker, result);
            db.Set<Payslip>().Add(payslip);
            db.Set<PayslipLine>().AddRange(lines);
            gross += result.Gross;
            net += result.Net;
            employer += result.EmployerContributions;
            cost += result.TotalCost;
            if (result.Net.Amount < 0m)
            {
                warnings.Add($"{worker.FullName} has negative net pay. Reduce the deductions before submitting.");
            }
        }

        run.RecordCalculation(workers.Count, gross, net, employer, cost, now);
        return new PayrollCalculationOutcome(workers.Count, warnings);
    }

    /// <summary>
    /// Before submit/approve: the people and salaries on the payslips must still match the workforce.
    /// Catches a hire activated, an end date set or cancelled, or a salary changed after the calculation.
    /// </summary>
    public async Task EnsureWorkforceUnchangedAsync(PayrollRun run, IReadOnlyList<Payslip> payslips, CancellationToken ct)
    {
        var workers = await LoadEligibleWorkersAsync(db, run, ct);
        var byWorker = payslips.ToDictionary(p => p.WorkerId);
        string? problem = null;
        foreach (var worker in workers)
        {
            if (!byWorker.Remove(worker.Id, out var payslip))
            {
                problem = $"{worker.FullName} is now payable in this period but has no payslip";
                break;
            }

            var from = worker.StartDate!.Value > run.PeriodStart ? worker.StartDate.Value : run.PeriodStart;
            var to = worker.EndDate is { } end && end < run.PeriodEnd ? end : run.PeriodEnd;
            if (payslip.AnnualSalary != worker.Compensation || payslip.PaidDays != PayrollCalendar.WorkingDaysBetween(from, to))
            {
                problem = $"{worker.FullName}'s salary or dates changed";
                break;
            }
        }

        problem ??= byWorker.Values.FirstOrDefault() is { } extra ? $"{extra.WorkerName} is no longer payable in this period" : null;
        if (problem is not null)
        {
            throw new ConflictException($"The workforce changed after this run was calculated ({problem}). Recalculate the run before continuing.");
        }
    }

    public static async Task<List<Worker>> LoadEligibleWorkersAsync(IAppDb db, PayrollRun run, CancellationToken ct)
    {
        // Payroll is a batch over one country's employees of one organization; it has to see all of them.
        var candidates = await db.Set<Worker>()
            .Where(PayrollEligibility.EmployeesOn(run.CountryCode, run.PeriodStart, run.PeriodEnd))
            .OrderBy(w => w.LastName).ThenBy(w => w.FirstName).ThenBy(w => w.Id)
            .ToListAsync(ct);
        // Worker.IsEngagedDuring is the rule of record; the SQL predicate above is only its pre-filter.
        return candidates.Where(w => w.IsEngagedDuring(run.PeriodStart, run.PeriodEnd)).ToList();
    }

    private static string Truncate(string text, int max) => text.Length > max ? text[..max] : text;
}
