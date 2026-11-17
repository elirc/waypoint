using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;

namespace Waypoint.Application.Identity;

/// <summary>Everything the web layer needs to issue a session cookie. Contains no secrets.</summary>
public sealed record SessionIdentity(
    Guid UserId,
    Guid OrganizationId,
    string OrganizationName,
    Guid MembershipId,
    OrgRole Role,
    Guid? WorkerId,
    string Email,
    string FullName,
    bool IsPlatformAdmin,
    string SecurityStamp);

public sealed record RegisterOrganizationCommand(string OrganizationName, string CountryCode, string BillingCurrency, string FullName, string Email, string Password);

/// <summary>Self-serve sign-up: creates the organization, its first user and the owner membership in one transaction.</summary>
public sealed class RegisterOrganization(IAppDb db, IPasswordHasher hasher, TimeProvider clock) : IUseCase
{
    public async Task<SessionIdentity> Handle(RegisterOrganizationCommand command, CancellationToken ct)
    {
        var email = User.NormalizeEmail(command.Email);
        new Validator()
            .Required(command.OrganizationName, "organizationName", "Company name", 120)
            .Required(command.FullName, "fullName", "Your name", 120)
            .Must(command.CountryCode?.Trim().Length == 2, "countryCode", "Choose a country.")
            .Must(Currencies.IsKnown(command.BillingCurrency), "billingCurrency", "Choose a billing currency.")
            .Email(command.Email, "email")
            .Password(command.Password, "password")
            .ThrowIfInvalid();

        if (await db.Set<User>().AnyAsync(u => u.Email == email, ct))
        {
            // Deliberately a field error, not a silent success: sign-up is not an authentication oracle worth hiding
            // (the same fact is discoverable through the invitation flow), and a clear message saves support tickets.
            throw new ValidationException(new Dictionary<string, string[]> { ["email"] = ["An account with this email already exists. Sign in instead."] });
        }

        var organization = Organization.Create(command.OrganizationName, command.CountryCode!, command.BillingCurrency);
        var user = User.Create(email, command.FullName, hasher.Hash(command.Password));
        user.RecordSuccessfulLogin(clock.GetUtcNow());
        var membership = Membership.Create(user.Id, organization.Id, OrgRole.Owner);
        db.Set<Organization>().Add(organization);
        db.Set<User>().Add(user);
        db.Set<Membership>().Add(membership);
        await db.SaveChangesAsync(ct);
        return SessionIdentities.From(user, membership, organization.Name);
    }
}

public sealed record SignInCommand(string Email, string Password);

/// <summary>
/// Verifies credentials. Every failure — unknown email, wrong password, locked account, no membership —
/// returns the same <c>null</c>, and unknown emails still pay for a hash, so responses do not reveal which accounts exist.
/// </summary>
public sealed class SignIn(IAppDb db, IPasswordHasher hasher, TimeProvider clock) : IUseCase
{
    // A valid hash of a random value: verifying against it costs the same as a real check.
    private static string? _decoyHash;

    public async Task<SessionIdentity?> Handle(SignInCommand command, CancellationToken ct)
    {
        var email = User.NormalizeEmail(command.Email);
        var password = command.Password ?? "";
        var now = clock.GetUtcNow();
        var user = await db.Set<User>().FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user is null)
        {
            _decoyHash ??= hasher.Hash(Tokens.NewToken());
            hasher.Verify(_decoyHash, password);
            return null;
        }

        if (user.IsLockedOut(now))
        {
            return null;
        }

        if (!hasher.Verify(user.PasswordHash, password))
        {
            user.RecordFailedLogin(now);
            await db.SaveChangesAsync(ct);
            return null;
        }

        var session = await SessionIdentities.FirstForUserAsync(db, user, preferredOrganizationId: null, ct);
        if (session is null)
        {
            return null;
        }

        user.RecordSuccessfulLogin(now);
        await db.SaveChangesAsync(ct);
        return session;
    }
}

public sealed record OrganizationChoice(Guid OrganizationId, string Name, OrgRole Role);

/// <summary>Lets a user who belongs to several organizations list them and hop between them.</summary>
public sealed class SwitchOrganization(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<IReadOnlyList<OrganizationChoice>> ListAsync(CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        return await (
            from m in db.Set<Membership>()
            join o in db.Set<Organization>() on m.OrganizationId equals o.Id
            where m.UserId == userId
            orderby o.Name
            select new OrganizationChoice(o.Id, o.Name, m.Role)).ToListAsync(ct);
    }

    public async Task<SessionIdentity> Handle(Guid organizationId, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var user = await db.Set<User>().FirstAsync(u => u.Id == userId, ct);
        return await SessionIdentities.FirstForUserAsync(db, user, organizationId, ct)
            ?? throw new NotFoundException("Organization");
    }
}

/// <summary>Checks that a session cookie still matches the membership it was issued for (role changes and removals revoke it).</summary>
public sealed class SessionValidator(IAppDb db) : IScoped
{
    /// <param name="claimsPlatformAdmin">What the cookie says; a session that claims operator rights the user no longer has is not current.</param>
    public Task<bool> IsCurrentAsync(Guid membershipId, string securityStamp, bool claimsPlatformAdmin, CancellationToken ct) =>
        (from m in db.Set<Membership>()
         join u in db.Set<User>() on m.UserId equals u.Id
         where m.Id == membershipId && m.SecurityStamp == securityStamp && (!claimsPlatformAdmin || u.IsPlatformAdmin)
         select m.Id).AnyAsync(ct);
}

public sealed record ChangePasswordCommand(string CurrentPassword, string NewPassword);

/// <summary>
/// Changes the password and signs the user out everywhere else: a password change is what someone does when they
/// suspect a session was stolen. Returns a fresh session for the caller so they stay signed in on this device.
/// </summary>
public sealed class ChangePassword(IAppDb db, ICurrentUser currentUser, IPasswordHasher hasher) : IUseCase
{
    public async Task<SessionIdentity> Handle(ChangePasswordCommand command, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var user = await db.Set<User>().FirstAsync(u => u.Id == userId, ct);
        var validator = new Validator().Password(command.NewPassword, "newPassword");
        validator.Must(hasher.Verify(user.PasswordHash, command.CurrentPassword ?? ""), "currentPassword", "That is not your current password.");
        validator.ThrowIfInvalid();
        user.ChangePassword(hasher.Hash(command.NewPassword));
        var memberships = await db.Set<Membership>().Where(m => m.UserId == userId).ToListAsync(ct);
        memberships.ForEach(m => m.RotateSecurityStamp());
        await db.SaveChangesAsync(ct);
        return await SessionIdentities.FirstForUserAsync(db, user, currentUser.OrganizationId, ct)
            ?? throw new NotFoundException("Membership");
    }
}

internal static class SessionIdentities
{
    public static SessionIdentity From(User user, Membership membership, string organizationName) => new(
        user.Id, membership.OrganizationId, organizationName, membership.Id, membership.Role, membership.WorkerId,
        user.Email, user.FullName, user.IsPlatformAdmin, membership.SecurityStamp);

    public static async Task<SessionIdentity?> FirstForUserAsync(IAppDb db, User user, Guid? preferredOrganizationId, CancellationToken ct)
    {
        var query =
            from m in db.Set<Membership>()
            join o in db.Set<Organization>() on m.OrganizationId equals o.Id
            where m.UserId == user.Id && (preferredOrganizationId == null || m.OrganizationId == preferredOrganizationId)
            orderby m.CreatedAt
            select new { Membership = m, OrganizationName = o.Name };
        var row = await query.FirstOrDefaultAsync(ct);
        return row is null ? null : From(user, row.Membership, row.OrganizationName);
    }
}
