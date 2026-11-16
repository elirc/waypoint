using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.Reporting;
using Waypoint.Domain.Benefits;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Benefits;

public sealed record BenefitPlanDto(
    Guid Id, string Name, BenefitKind Kind, string CountryCode, string? Provider, string? Description, Money EmployerMonthlyCost, Money EmployeeMonthlyContribution,
    BenefitEligibility Eligibility, DateOnly? EnrollmentOpensOn, DateOnly? EnrollmentClosesOn, int NewHireWindowDays, BenefitPlanStatus Status, int EnrolledCount);

public sealed record EnrollmentDto(
    Guid Id, Guid PlanId, string PlanName, BenefitKind Kind, Guid WorkerId, string WorkerName, EnrollmentStatus Status,
    DateOnly? EffectiveFrom, DateOnly? EffectiveTo, Money EmployeeMonthlyContribution, Money EmployerMonthlyCost);

/// <param name="Enrollment">The worker's live answer to the plan (enrolled or waived), if any.</param>
/// <param name="Blocker">Why the worker cannot enroll right now, or null if they can.</param>
public sealed record MyPlanDto(BenefitPlanDto Plan, EnrollmentDto? Enrollment, string? Blocker);

public sealed record MyBenefitsDto(IReadOnlyList<MyPlanDto> Plans, IReadOnlyList<EnrollmentDto> History, Money MonthlyDeductions);

public sealed record WorkerOptionDto(Guid Id, string Name);

public sealed record BenefitPlanDetailDto(BenefitPlanDto Plan, PagedResult<EnrollmentDto> Enrollments, IReadOnlyList<WorkerOptionDto> EligibleWorkers);

internal static class BenefitRules
{
    public static IQueryable<BenefitPlanDto> Project(IAppDb db, IQueryable<BenefitPlan> plans) => plans.Select(p => new BenefitPlanDto(
        p.Id, p.Name, p.Kind, p.CountryCode, p.Provider, p.Description, p.EmployerMonthlyCost, p.EmployeeMonthlyContribution,
        p.Eligibility, p.EnrollmentOpensOn, p.EnrollmentClosesOn, p.NewHireWindowDays, p.Status,
        db.Set<BenefitEnrollment>().Count(e => e.PlanId == p.Id && e.Status == EnrollmentStatus.Enrolled)));

    public static IQueryable<EnrollmentDto> Enrollments(IAppDb db, IQueryable<BenefitEnrollment> source) =>
        from enrollment in source
        join plan in db.Set<BenefitPlan>() on enrollment.PlanId equals plan.Id
        join worker in db.Set<Worker>() on enrollment.WorkerId equals worker.Id
        select new EnrollmentDto(enrollment.Id, plan.Id, plan.Name, plan.Kind, worker.Id, worker.FirstName + " " + worker.LastName, enrollment.Status,
            enrollment.EffectiveFrom, enrollment.EffectiveTo, enrollment.EmployeeMonthlyContribution, enrollment.EmployerMonthlyCost);

    /// <summary>The next time the plan's annual window opens, for the "closed" message.</summary>
    public static string ClosedMessage(BenefitPlan plan, DateOnly today)
    {
        if (plan.EnrollmentOpensOn is not { } opens)
        {
            return "Enrollment for this plan is closed.";
        }

        return opens > today
            ? $"Enrollment opens on {opens.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}."
            : $"Enrollment closed on {plan.EnrollmentClosesOn!.Value.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}. Ask HR if you have had a qualifying life event.";
    }
}

public sealed class BenefitQueries(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<PagedResult<BenefitPlanDto>> PlansAsync(PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.BenefitsManage);
        return await BenefitRules.Project(db, db.Set<BenefitPlan>().OrderBy(p => p.Status).ThenBy(p => p.CountryCode).ThenBy(p => p.Name).ThenBy(p => p.Id)).ToPagedAsync(page, ct);
    }

    /// <summary>One plan with its enrollments and the workers HR could still enroll in it.</summary>
    public async Task<BenefitPlanDetailDto> PlanAsync(Guid planId, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.BenefitsManage);
        var entity = await db.Set<BenefitPlan>().FirstOrDefaultAsync(p => p.Id == planId, ct) ?? throw new NotFoundException("Benefit plan");
        var plan = await BenefitRules.Project(db, db.Set<BenefitPlan>().Where(p => p.Id == planId)).FirstAsync(ct);
        var enrollments = await BenefitRules.Enrollments(db, db.Set<BenefitEnrollment>().Where(e => e.PlanId == planId).OrderBy(e => e.Status).ThenByDescending(e => e.DecidedAt).ThenBy(e => e.Id))
            .ToPagedAsync(page, ct);

        var candidates = await db.Set<Worker>()
            .Where(w => w.CountryCode == entity.CountryCode && (w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding)
                && !db.Set<BenefitEnrollment>().Any(e => e.PlanId == planId && e.WorkerId == w.Id && e.Status == EnrollmentStatus.Enrolled))
            .OrderBy(w => w.FirstName).ThenBy(w => w.LastName).ThenBy(w => w.Id)
            .Take(200)
            .ToListAsync(ct);
        var eligible = candidates.Where(w => entity.IneligibilityReason(w) is null).Select(w => new WorkerOptionDto(w.Id, w.FullName)).ToList();
        return new BenefitPlanDetailDto(plan, enrollments, eligible);
    }

    public async Task<PagedResult<EnrollmentDto>> EnrollmentsAsync(PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.BenefitsManage);
        return await BenefitRules.Enrollments(db, db.Set<BenefitEnrollment>().Where(e => e.Status == EnrollmentStatus.Enrolled).OrderByDescending(e => e.DecidedAt).ThenBy(e => e.Id))
            .ToPagedAsync(page, ct);
    }

    /// <summary>The plans offered where the worker works, each with the worker's answer and whether they can enroll today.</summary>
    public async Task<MyBenefitsDto> MineAsync(CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        var today = clock.Today();

        // Plans for one country and enrollments of one worker: small, bounded sets.
        var planEntities = await db.Set<BenefitPlan>().Where(p => p.CountryCode == worker.CountryCode && p.Status == BenefitPlanStatus.Active)
            .OrderBy(p => p.Kind).ThenBy(p => p.Name).ThenBy(p => p.Id).Take(100).ToListAsync(ct);
        var planIds = planEntities.Select(p => p.Id).ToList();
        var planDtos = await BenefitRules.Project(db, db.Set<BenefitPlan>().Where(p => planIds.Contains(p.Id))).ToListAsync(ct);
        var mine = await BenefitRules.Enrollments(db, db.Set<BenefitEnrollment>().Where(e => e.WorkerId == workerId).OrderByDescending(e => e.DecidedAt).ThenBy(e => e.Id)).Take(200).ToListAsync(ct);

        var plans = new List<MyPlanDto>();
        foreach (var plan in planEntities)
        {
            var reason = plan.IneligibilityReason(worker);
            if (reason is not null && !mine.Any(e => e.PlanId == plan.Id && e.Status == EnrollmentStatus.Enrolled))
            {
                continue; // a plan the worker can never join is noise, unless they are somehow already in it
            }

            var live = mine.FirstOrDefault(e => e.PlanId == plan.Id && e.Status != EnrollmentStatus.Ended);
            var blocker = reason ?? (plan.IsOpenFor(today, worker.StartDate) ? null : BenefitRules.ClosedMessage(plan, today));
            plans.Add(new MyPlanDto(planDtos.First(p => p.Id == plan.Id), live, blocker));
        }

        var payCurrency = worker.Compensation.Currency;
        var deductions = Money.Sum(mine.Where(e => e.Status == EnrollmentStatus.Enrolled && e.EmployeeMonthlyContribution.Currency == payCurrency).Select(e => e.EmployeeMonthlyContribution), payCurrency);
        return new MyBenefitsDto(plans, mine.Where(e => e.Status == EnrollmentStatus.Ended).ToList(), deductions);
    }
}

public sealed record SaveBenefitPlanCommand(
    string? Name, BenefitKind Kind, string? CountryCode, string? Provider, string? Description, decimal? EmployerMonthlyCost, decimal? EmployeeMonthlyContribution,
    BenefitEligibility Eligibility, DateOnly? EnrollmentOpensOn, DateOnly? EnrollmentClosesOn, int? NewHireWindowDays = null);

public sealed class ManageBenefitPlans(IAppDb db, ICurrentUser currentUser, IAuditLog audit) : IUseCase
{
    public async Task<Guid> CreateAsync(SaveBenefitPlanCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.BenefitsManage);
        var country = Validate(command, null);
        var plan = BenefitPlan.Create(currentUser.OrganizationId, command.Name!, command.Kind, country.Code, command.Provider, command.Description,
            command.EmployerMonthlyCost!.Value, command.EmployeeMonthlyContribution!.Value, command.Eligibility, command.EnrollmentOpensOn, command.EnrollmentClosesOn,
            command.NewHireWindowDays ?? BenefitPlan.DefaultNewHireWindowDays);
        db.Set<BenefitPlan>().Add(plan);
        audit.Record("benefit_plan.created", nameof(BenefitPlan), plan.Id, $"Created {plan.Kind.ToString().ToLowerInvariant()} plan '{plan.Name}' for {country.Name}");
        await db.SaveChangesAsync(ct);
        return plan.Id;
    }

    /// <summary>The country cannot change (it fixes the currency); everything else can. Existing enrollments keep their agreed contribution.</summary>
    public async Task UpdateAsync(Guid planId, SaveBenefitPlanCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.BenefitsManage);
        var plan = await db.Set<BenefitPlan>().FirstOrDefaultAsync(p => p.Id == planId, ct) ?? throw new NotFoundException("Benefit plan");
        Validate(command, plan.CountryCode);
        plan.Update(command.Name!, command.Kind, command.Provider, command.Description, command.EmployerMonthlyCost!.Value, command.EmployeeMonthlyContribution!.Value,
            command.Eligibility, command.EnrollmentOpensOn, command.EnrollmentClosesOn, command.NewHireWindowDays ?? plan.NewHireWindowDays);
        audit.Record("benefit_plan.updated", nameof(BenefitPlan), plan.Id, $"Updated plan '{plan.Name}'");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Stops new enrollments. People already enrolled stay covered until their enrollment is ended.</summary>
    public async Task ArchiveAsync(Guid planId, CancellationToken ct)
    {
        currentUser.Require(Permissions.BenefitsManage);
        var plan = await db.Set<BenefitPlan>().FirstOrDefaultAsync(p => p.Id == planId, ct) ?? throw new NotFoundException("Benefit plan");
        plan.Archive();
        audit.Record("benefit_plan.archived", nameof(BenefitPlan), plan.Id, $"Archived plan '{plan.Name}'");
        await db.SaveChangesAsync(ct);
    }

    private static CountryProfile Validate(SaveBenefitPlanCommand command, string? fixedCountry)
    {
        var country = CountryCatalog.Find(fixedCountry ?? command.CountryCode);
        var validator = new Validator()
            .Required(command.Name, "name", "Plan name", 120)
            .Must(country is not null, "countryCode", "Choose a supported country.")
            .Must(Enum.IsDefined(command.Kind), "kind", "Choose a benefit type.")
            .Must(Enum.IsDefined(command.Eligibility), "eligibility", "Choose who is eligible.")
            .MaxLength(command.Provider, "provider", "Provider", 120)
            .MaxLength(command.Description, "description", "Description", 1000)
            .Must(command.EmployerMonthlyCost is >= 0m, "employerMonthlyCost", "Enter the monthly employer cost (0 if none).")
            .Must(command.EmployeeMonthlyContribution is >= 0m, "employeeMonthlyContribution", "Enter the monthly employee contribution (0 if none).")
            .Must((command.EnrollmentOpensOn is null) == (command.EnrollmentClosesOn is null), "enrollmentClosesOn", "Give both dates, or leave both empty for a plan that is open all year.")
            .Must(command.EnrollmentOpensOn is not { } o || command.EnrollmentClosesOn is not { } c || c >= o, "enrollmentClosesOn", "The window cannot close before it opens.")
            .Must(command.NewHireWindowDays is null or (>= 0 and <= 365), "newHireWindowDays", "Enter 0–365 days.");
        if (country is not null)
        {
            var places = Currencies.DecimalPlaces(country.Currency);
            validator
                .Must(command.EmployerMonthlyCost is not { } er || decimal.Round(er, places) == er, "employerMonthlyCost", $"{country.Currency} amounts have {places} decimal places.")
                .Must(command.EmployeeMonthlyContribution is not { } ee || decimal.Round(ee, places) == ee, "employeeMonthlyContribution", $"{country.Currency} amounts have {places} decimal places.");
        }

        validator.ThrowIfInvalid();
        return country!;
    }
}

/// <summary>Enroll, waive and end. Self-service calls act on the caller's own worker record; the <c>ForWorker</c> variants are HR's.</summary>
public sealed class BenefitEnrollments(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public Task<Guid> EnrollAsync(Guid planId, CancellationToken ct) => EnrollCoreAsync(planId, currentUser.RequireWorkerId(), byHr: false, ct);

    /// <summary>HR may enroll outside the window (a qualifying life event), but never someone the plan does not cover.</summary>
    public Task<Guid> EnrollWorkerAsync(Guid planId, Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.BenefitsManage);
        return EnrollCoreAsync(planId, workerId, byHr: true, ct);
    }

    public async Task WaiveAsync(Guid planId, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var (plan, worker) = await LoadAsync(planId, workerId, ct);
        if (plan.IneligibilityReason(worker) is { } reason)
        {
            throw new ConflictException(reason);
        }

        var live = await db.Set<BenefitEnrollment>().FirstOrDefaultAsync(e => e.PlanId == planId && e.WorkerId == workerId && e.Status != EnrollmentStatus.Ended, ct);
        if (live is not null)
        {
            throw new ConflictException(live.Status == EnrollmentStatus.Enrolled ? "You are enrolled in this plan. Opt out instead." : "You have already declined this plan.");
        }

        var waiver = BenefitEnrollment.Waive(plan, workerId, clock.GetUtcNow());
        db.Set<BenefitEnrollment>().Add(waiver);
        audit.Record("benefit_enrollment.waived", nameof(BenefitEnrollment), waiver.Id, $"{worker.FullName} declined '{plan.Name}'");
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Opt out (the worker) or end cover (HR). Cover and contributions stop at the end of the current month.</summary>
    public async Task EndAsync(Guid enrollmentId, CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated)
        {
            throw new ForbiddenException("Sign in to change an enrollment.");
        }

        var enrollment = await db.Set<BenefitEnrollment>().FirstOrDefaultAsync(e => e.Id == enrollmentId, ct) ?? throw new NotFoundException("Enrollment");
        var isOwner = currentUser.WorkerId == enrollment.WorkerId;
        if (!isOwner && !currentUser.Can(Permissions.BenefitsManage))
        {
            throw new NotFoundException("Enrollment");
        }

        var (plan, worker) = await LoadAsync(enrollment.PlanId, enrollment.WorkerId, ct);
        enrollment.End(clock.Today(), clock.GetUtcNow());
        audit.Record("benefit_enrollment.ended", nameof(BenefitEnrollment), enrollment.Id, $"{worker.FullName}'s cover under '{plan.Name}' ends {enrollment.EffectiveTo:yyyy-MM-dd}");
        if (!isOwner)
        {
            await notifier.NotifyWorkerAsync(worker.Id, "Benefit cover ending", $"Your cover under {plan.Name} ends on {enrollment.EffectiveTo!.Value.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}.", "/me/benefits", ct);
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task<Guid> EnrollCoreAsync(Guid planId, Guid workerId, bool byHr, CancellationToken ct)
    {
        var (plan, worker) = await LoadAsync(planId, workerId, ct);
        var today = clock.Today();
        if (plan.IneligibilityReason(worker) is { } reason)
        {
            throw new ConflictException(reason);
        }

        if (!byHr && !plan.IsOpenFor(today, worker.StartDate))
        {
            throw new ConflictException(BenefitRules.ClosedMessage(plan, today));
        }

        var live = await db.Set<BenefitEnrollment>().FirstOrDefaultAsync(e => e.PlanId == planId && e.WorkerId == workerId && e.Status != EnrollmentStatus.Ended, ct);
        if (live is { Status: EnrollmentStatus.Enrolled })
        {
            throw new ConflictException($"{(byHr ? worker.FullName + " is" : "You are")} already enrolled in this plan.");
        }

        if (live is not null)
        {
            db.Set<BenefitEnrollment>().Remove(live); // a waiver is only a marker; enrolling replaces it
        }

        var enrollment = BenefitEnrollment.Enroll(plan, workerId, today, clock.GetUtcNow());
        db.Set<BenefitEnrollment>().Add(enrollment);
        audit.Record("benefit_enrollment.enrolled", nameof(BenefitEnrollment), enrollment.Id,
            $"{worker.FullName} enrolled in '{plan.Name}' from {enrollment.EffectiveFrom:yyyy-MM-dd}{(byHr ? " (by HR)" : "")}", new { planId, workerId, contribution = enrollment.EmployeeMonthlyContribution.Amount });
        if (byHr)
        {
            await notifier.NotifyWorkerAsync(workerId, "You were enrolled in a benefit", $"{currentUser.DisplayName} enrolled you in {plan.Name}, starting {enrollment.EffectiveFrom!.Value.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}.", "/me/benefits", ct);
        }

        await db.SaveChangesAsync(ct);
        return enrollment.Id;
    }

    private async Task<(BenefitPlan Plan, Worker Worker)> LoadAsync(Guid planId, Guid workerId, CancellationToken ct)
    {
        var plan = await db.Set<BenefitPlan>().FirstOrDefaultAsync(p => p.Id == planId, ct) ?? throw new NotFoundException("Benefit plan");
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        return (plan, worker);
    }
}

/// <summary>
/// Payroll seam: one <see cref="PayrollInputKind.Deduction"/> per enrollment per covered month.
/// Nothing is stored until payroll confirms: the input's <see cref="PayrollInput.SourceId"/> is the derived id of the
/// (enrollment, month) pair, and <see cref="MarkIncludedAsync"/> inserts the row with that id. See docs/journal/33.
/// </summary>
public sealed class BenefitDeductionPayrollInputs(IAppDb db, TimeProvider clock) : IPayrollInputProvider
{
    public const string SourceType = "benefit_contribution";
    public const string Code = "BENEFIT";

    public async Task<IReadOnlyList<PayrollInput>> GetInputsAsync(IReadOnlyCollection<Guid> workerIds, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct)
    {
        if (workerIds.Count == 0)
        {
            return [];
        }

        var due = await DueAsync(workerIds, periodEnd, ct);
        if (due.Count == 0)
        {
            return [];
        }

        var enrollmentIds = due.Select(d => d.Enrollment.Id).Distinct().ToList();
        var alreadyIncluded = (await db.Set<BenefitContribution>().Where(c => enrollmentIds.Contains(c.EnrollmentId)).Select(c => c.Id).ToListAsync(ct)).ToHashSet();
        return due
            .Where(d => !alreadyIncluded.Contains(d.Id))
            .OrderBy(d => d.Month).ThenBy(d => d.Id)
            .Select(d => new PayrollInput(
                d.Enrollment.WorkerId, PayrollInputKind.Deduction, Code,
                $"{d.PlanName} – {d.Month.ToString("MMM yyyy", CultureInfo.InvariantCulture)}",
                d.Enrollment.EmployeeMonthlyContribution, 1m, SourceType, d.Id))
            .ToList();
    }

    public async Task MarkIncludedAsync(IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId, CancellationToken ct)
    {
        var mine = inputs.Where(i => i.SourceType == SourceType).DistinctBy(i => i.SourceId).ToList();
        if (mine.Count == 0)
        {
            return;
        }

        // The derived id cannot be reversed, so rebuild the candidates and look each input up among them.
        // The horizon is generous on purpose: payroll may legitimately be finalised for a period that ends after today.
        var horizon = clock.Today().AddMonths(12);
        var candidates = (await DueAsync(mine.Select(i => i.WorkerId).Distinct().ToList(), horizon, ct)).ToDictionary(d => d.Id);
        var ids = mine.Select(i => i.SourceId).ToList();
        var existing = await db.Set<BenefitContribution>().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var now = clock.GetUtcNow();
        foreach (var input in mine)
        {
            if (existing.TryGetValue(input.SourceId, out var recorded))
            {
                if (recorded.PayrollRunId != payrollRunId)
                {
                    throw new InvalidOperationException("This benefit contribution was already deducted in another payroll run.");
                }

                continue; // same run marking twice: nothing to do
            }

            if (!candidates.TryGetValue(input.SourceId, out var due))
            {
                throw new InvalidOperationException("Payroll tried to mark a benefit contribution that does not exist in this organization.");
            }

            db.Set<BenefitContribution>().Add(BenefitContribution.Record(due.Enrollment, due.Month, payrollRunId, now));
        }

        // Flushed here, inside payroll's transaction, so "never returned again" does not depend on what the caller does next.
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Every (enrollment, month) with a non-zero contribution whose month starts on or before <paramref name="upTo"/>.</summary>
    private async Task<List<Due>> DueAsync(IReadOnlyCollection<Guid> workerIds, DateOnly upTo, CancellationToken ct)
    {
        var rows = await (
            from enrollment in db.Set<BenefitEnrollment>()
            join plan in db.Set<BenefitPlan>() on enrollment.PlanId equals plan.Id
            where workerIds.Contains(enrollment.WorkerId)
                && enrollment.Status != EnrollmentStatus.Waived
                && enrollment.EffectiveFrom != null && enrollment.EffectiveFrom <= upTo
                && enrollment.EmployeeMonthlyContribution.Amount > 0m
            select new { Enrollment = enrollment, PlanName = plan.Name }).ToListAsync(ct);
        return rows
            .SelectMany(r => r.Enrollment.CoveredMonths(upTo).Select(month => new Due(BenefitContribution.IdFor(r.Enrollment.Id, month), r.Enrollment, r.PlanName, month)))
            .ToList();
    }

    private sealed record Due(Guid Id, BenefitEnrollment Enrollment, string PlanName, DateOnly Month);
}
