using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Identity;

// ─────────────────────────────────────────────────────────────────────────────
// REFERENCE SLICE. Every module copies this shape:
//   command/DTO records → one use-case class per operation → permission check first →
//   validate everything → load (tenant filter does the scoping) → call domain methods →
//   audit + notify → one SaveChanges.
// ─────────────────────────────────────────────────────────────────────────────

public sealed record TeamMemberDto(Guid MembershipId, Guid UserId, string FullName, string Email, OrgRole Role, Guid? WorkerId, DateTimeOffset? LastLoginAt);

public sealed record PendingInvitationDto(Guid Id, string Email, string FullName, OrgRole Role, DateTimeOffset ExpiresAt);

public sealed record TeamDto(IReadOnlyList<TeamMemberDto> Members, IReadOnlyList<PendingInvitationDto> Invitations);

public sealed class ListTeam(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<TeamDto> Handle(CancellationToken ct)
    {
        currentUser.Require(Permissions.TeamManage);
        var organizationId = currentUser.OrganizationId;
        var now = clock.GetUtcNow();

        // Membership is not tenant-filtered (see Membership), so the organization filter here is explicit and essential.
        var members = await (
            from m in db.Set<Membership>()
            join u in db.Set<User>() on m.UserId equals u.Id
            where m.OrganizationId == organizationId && m.Role != OrgRole.Worker
            orderby u.FullName, u.Id
            select new TeamMemberDto(m.Id, u.Id, u.FullName, u.Email, m.Role, m.WorkerId, u.LastLoginAt)).ToListAsync(ct);

        var invitations = await db.Set<Invitation>()
            .Where(i => i.AcceptedAt == null && i.RevokedAt == null && i.ExpiresAt > now && i.Role != OrgRole.Worker)
            .OrderBy(i => i.Email)
            .Select(i => new PendingInvitationDto(i.Id, i.Email, i.FullName, i.Role, i.ExpiresAt))
            .ToListAsync(ct);

        return new TeamDto(members, invitations);
    }
}

public sealed record InviteMemberCommand(string Email, string FullName, OrgRole Role, Guid? WorkerId = null);

/// <param name="AcceptPath">App-relative single-use link, e.g. <c>/accept-invite/…</c>. Shown once so it can be shared if email is not configured.</param>
public sealed record InvitationCreated(Guid InvitationId, string AcceptPath);

/// <summary>
/// Invites a colleague (needs team.manage) or a worker to the self-service portal (needs workers.manage).
/// The People module calls this with <see cref="OrgRole.Worker"/> when onboarding starts.
/// </summary>
public sealed class InviteMember(IAppDb db, ICurrentUser currentUser, IAuditLog audit, IEmailSender email, TimeProvider clock) : IUseCase
{
    public async Task<InvitationCreated> Handle(InviteMemberCommand command, CancellationToken ct)
    {
        currentUser.Require(command.Role == OrgRole.Worker ? Permissions.WorkersManage : Permissions.TeamManage);
        var organizationId = currentUser.OrganizationId;
        var normalizedEmail = User.NormalizeEmail(command.Email);
        var now = clock.GetUtcNow();

        var validator = new Validator()
            .Email(command.Email, "email")
            .Required(command.FullName, "fullName", "Full name", 120)
            .Must(command.Role != OrgRole.Owner, "role", "An organization has exactly one owner.")
            .Must(command.Role != OrgRole.Worker || command.WorkerId is not null, "workerId", "Choose the worker to invite.");
        validator.ThrowIfInvalid();

        if (command.WorkerId is { } workerId)
        {
            var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");

            // A worker invitation creates the login that receives the worker's payslips and alone may change their bank
            // details. It must go to the address on the worker's record, and only while the worker has no login yet;
            // otherwise anyone with workers.manage could invite an address they control and become that worker
            // (review finding F1, journal chapter 91).
            if (!string.Equals(normalizedEmail, worker.Email, StringComparison.Ordinal))
            {
                throw new ValidationException(new Dictionary<string, string[]> { ["email"] = ["A worker can only be invited at the email address on their worker record."] });
            }

            var alreadyLinked = worker.UserId is not null
                || await db.Set<Membership>().AnyAsync(m => m.OrganizationId == organizationId && m.WorkerId == workerId, ct);
            if (alreadyLinked)
            {
                throw new ConflictException("This worker already has a Waypoint login.");
            }
        }

        var alreadyMember = await (
            from m in db.Set<Membership>()
            join u in db.Set<User>() on m.UserId equals u.Id
            where m.OrganizationId == organizationId && u.Email == normalizedEmail
            select m.Id).AnyAsync(ct);
        if (alreadyMember)
        {
            throw new ConflictException("That person is already a member of this organization.");
        }

        // Re-inviting replaces any pending invitation, so only the newest link works.
        var pending = await db.Set<Invitation>()
            .Where(i => i.Email == normalizedEmail && i.AcceptedAt == null && i.RevokedAt == null)
            .ToListAsync(ct);
        pending.ForEach(i => i.Revoke(now));

        var token = Tokens.NewToken();
        var invitation = Invitation.Create(organizationId, normalizedEmail, command.FullName, command.Role, command.WorkerId, Tokens.Hash(token), currentUser.RequireUserId(), now);
        db.Set<Invitation>().Add(invitation);
        audit.Record("invitation.created", nameof(Invitation), invitation.Id, $"Invited {normalizedEmail} as {command.Role}");
        await db.SaveChangesAsync(ct);

        var acceptPath = $"/accept-invite/{token}";
        // Sent after commit: a failed email must not roll back the invitation (the link is also shown in the UI).
        await email.SendAsync(new EmailMessage(normalizedEmail, "You have been invited to Waypoint",
            $"Hello {invitation.FullName},\n\n{currentUser.DisplayName} invited you to join their organization on Waypoint.\nAccept the invitation: {{baseUrl}}{acceptPath}\n\nThe link expires in 7 days."), ct);
        return new InvitationCreated(invitation.Id, acceptPath);
    }
}

public sealed class RevokeInvitation(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task Handle(Guid invitationId, CancellationToken ct)
    {
        currentUser.RequireAny(Permissions.TeamManage, Permissions.WorkersManage);
        var invitation = await db.Set<Invitation>().FirstOrDefaultAsync(i => i.Id == invitationId, ct)
            ?? throw new NotFoundException("Invitation");
        currentUser.Require(invitation.Role == OrgRole.Worker ? Permissions.WorkersManage : Permissions.TeamManage);
        invitation.Revoke(clock.GetUtcNow());
        audit.Record("invitation.revoked", nameof(Invitation), invitation.Id, $"Revoked invitation for {invitation.Email}");
        await db.SaveChangesAsync(ct);
    }
}

public sealed record InvitationPreview(string OrganizationName, string Email, string FullName, OrgRole Role, bool AccountExists);

public sealed record AcceptInvitationCommand(string Token, string Password);

/// <summary>
/// Unauthenticated: the token IS the credential. Looks the invitation up by hash across tenants
/// (IgnoreQueryFilters is safe here precisely because the 256-bit token identifies a single row).
/// </summary>
public sealed class AcceptInvitation(IAppDb db, IPasswordHasher hasher, ITenantContext tenant, TimeProvider clock) : IUseCase
{
    public async Task<InvitationPreview?> PreviewAsync(string token, CancellationToken ct)
    {
        var invitation = await FindAsync(token, ct);
        if (invitation is null)
        {
            return null;
        }

        var organizationName = await db.Set<Organization>().Where(o => o.Id == invitation.OrganizationId).Select(o => o.Name).FirstAsync(ct);
        var accountExists = await db.Set<User>().AnyAsync(u => u.Email == invitation.Email, ct);
        return new InvitationPreview(organizationName, invitation.Email, invitation.FullName, invitation.Role, accountExists);
    }

    public async Task<SessionIdentity> Handle(AcceptInvitationCommand command, CancellationToken ct)
    {
        var invitation = await FindAsync(command.Token, ct) ?? throw new NotFoundException("Invitation");
        var now = clock.GetUtcNow();
        using var scope = tenant.Use(invitation.OrganizationId);

        var user = await db.Set<User>().FirstOrDefaultAsync(u => u.Email == invitation.Email, ct);
        if (user is null)
        {
            new Validator().Password(command.Password, "password").ThrowIfInvalid();
            user = User.Create(invitation.Email, invitation.FullName, hasher.Hash(command.Password));
            db.Set<User>().Add(user);
        }
        else if (!hasher.Verify(user.PasswordHash, command.Password ?? ""))
        {
            // The invitee already has a Waypoint login: they must prove it is theirs before we attach a new organization to it.
            throw new ValidationException(new Dictionary<string, string[]> { ["password"] = ["Enter the password of your existing Waypoint account."] });
        }

        invitation.Accept(now);
        var membership = Membership.Create(user.Id, invitation.OrganizationId, invitation.Role, invitation.WorkerId);
        db.Set<Membership>().Add(membership);
        if (invitation.WorkerId is { } workerId)
        {
            var worker = await db.Set<Worker>().FirstAsync(w => w.Id == workerId, ct);
            worker.LinkUser(user.Id);
        }

        user.RecordSuccessfulLogin(now);
        await db.SaveChangesAsync(ct);
        var organizationName = await db.Set<Organization>().Where(o => o.Id == invitation.OrganizationId).Select(o => o.Name).FirstAsync(ct);
        return SessionIdentities.From(user, membership, organizationName);
    }

    private async Task<Invitation?> FindAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 200)
        {
            return null;
        }

        var hash = Tokens.Hash(token);
        var invitation = await db.Set<Invitation>().IgnoreQueryFilters().FirstOrDefaultAsync(i => i.TokenHash == hash, ct);
        return invitation is not null && invitation.IsPending(clock.GetUtcNow()) ? invitation : null;
    }
}

public sealed record ChangeMemberRoleCommand(Guid MembershipId, OrgRole Role);

public sealed class ChangeMemberRole(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier) : IUseCase
{
    public async Task Handle(ChangeMemberRoleCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.TeamManage);
        var membership = await TeamRules.LoadManageableAsync(db, currentUser, command.MembershipId, ct);
        if (command.Role == OrgRole.Worker)
        {
            throw new ConflictException("Workers are managed from the People section, not by changing a role.");
        }

        var previous = membership.Role;
        membership.ChangeRole(command.Role);
        audit.Record("member.role_changed", nameof(Membership), membership.Id, $"Changed role from {previous} to {command.Role}", new { from = previous, to = command.Role });
        await notifier.NotifyUserAsync(membership.UserId, "Your role changed", $"You are now {command.Role} in this organization.", null, ct);
        await db.SaveChangesAsync(ct);
    }
}

public sealed class RemoveMember(IAppDb db, ICurrentUser currentUser, IAuditLog audit) : IUseCase
{
    public async Task Handle(Guid membershipId, CancellationToken ct)
    {
        currentUser.Require(Permissions.TeamManage);
        var membership = await TeamRules.LoadManageableAsync(db, currentUser, membershipId, ct);
        if (membership.Role == OrgRole.Owner)
        {
            throw new ConflictException("The owner cannot be removed.");
        }

        db.Set<Membership>().Remove(membership);
        audit.Record("member.removed", nameof(Membership), membership.Id, $"Removed a {membership.Role} from the organization");
        await db.SaveChangesAsync(ct);
    }
}

internal static class TeamRules
{
    /// <summary>Loads a staff membership of the CURRENT organization that the caller may change (never their own).</summary>
    public static async Task<Membership> LoadManageableAsync(IAppDb db, ICurrentUser currentUser, Guid membershipId, CancellationToken ct)
    {
        var organizationId = currentUser.OrganizationId;
        var membership = await db.Set<Membership>().FirstOrDefaultAsync(m => m.Id == membershipId && m.OrganizationId == organizationId, ct)
            ?? throw new NotFoundException("Team member");
        if (membership.UserId == currentUser.UserId)
        {
            throw new ConflictException("You cannot change your own membership. Ask another admin.");
        }

        return membership;
    }
}
