using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;

namespace Waypoint.Application.Identity;

public sealed record OrganizationDto(Guid Id, string Name, string LegalName, string CountryCode, string BillingCurrency, string? BillingEmail, string? TaxId, string? Address);

public sealed record UpdateOrganizationCommand(string Name, string LegalName, string CountryCode, string BillingCurrency, string? BillingEmail, string? TaxId, string? Address);

public sealed class OrganizationSettings(IAppDb db, ICurrentUser currentUser, IAuditLog audit) : IUseCase
{
    /// <summary>Any member may read their organization's profile (the name and currency appear all over the UI).</summary>
    public async Task<OrganizationDto> GetAsync(CancellationToken ct)
    {
        var o = await LoadAsync(ct);
        return new OrganizationDto(o.Id, o.Name, o.LegalName, o.CountryCode, o.BillingCurrency, o.BillingEmail, o.TaxId, o.Address);
    }

    public async Task UpdateAsync(UpdateOrganizationCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.OrgManage);
        var validator = new Validator()
            .Required(command.Name, "name", "Name", 120)
            .Required(command.LegalName, "legalName", "Legal name", 200)
            .Must(command.CountryCode?.Trim().Length == 2, "countryCode", "Choose a country.")
            .Must(Currencies.IsKnown(command.BillingCurrency), "billingCurrency", "Choose a billing currency.")
            .MaxLength(command.TaxId, "taxId", "Tax ID", 60)
            .MaxLength(command.Address, "address", "Address", 500);
        if (!string.IsNullOrWhiteSpace(command.BillingEmail))
        {
            validator.Email(command.BillingEmail, "billingEmail", "Billing email");
        }

        validator.ThrowIfInvalid();

        var organization = await LoadAsync(ct);
        organization.UpdateProfile(command.Name, command.LegalName, command.CountryCode!, command.BillingCurrency, command.BillingEmail, command.TaxId, command.Address);
        audit.Record("organization.updated", nameof(Organization), organization.Id, "Updated organization profile");
        await db.SaveChangesAsync(ct);
    }

    private async Task<Organization> LoadAsync(CancellationToken ct)
    {
        var organizationId = currentUser.OrganizationId;
        return await db.Set<Organization>().FirstOrDefaultAsync(o => o.Id == organizationId, ct)
            ?? throw new NotFoundException("Organization");
    }
}

public sealed record ApiKeyDto(Guid Id, string Name, string DisplayPrefix, OrgRole Role, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

public sealed record CreateApiKeyCommand(string Name, OrgRole Role);

/// <param name="Token">The full secret. Returned exactly once; only its hash is stored.</param>
public sealed record ApiKeyCreated(Guid Id, string Token);

public sealed class ManageApiKeys(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task<IReadOnlyList<ApiKeyDto>> ListAsync(CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        return await db.Set<ApiKey>()
            .OrderByDescending(k => k.CreatedAt).ThenBy(k => k.Id)
            .Select(k => new ApiKeyDto(k.Id, k.Name, k.DisplayPrefix, k.Role, k.CreatedAt, k.LastUsedAt, k.RevokedAt))
            .ToListAsync(ct);
    }

    public async Task<ApiKeyCreated> CreateAsync(CreateApiKeyCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        new Validator()
            .Required(command.Name, "name", "Key name", 80)
            .Must(command.Role is not (OrgRole.Owner or OrgRole.Worker), "role", "Choose Admin, HR, Finance or People manager.")
            .ThrowIfInvalid();

        var token = ApiKey.TokenPrefix + Tokens.NewToken();
        var key = ApiKey.Create(currentUser.OrganizationId, command.Name, token[..(ApiKey.TokenPrefix.Length + 6)], Tokens.Hash(token), command.Role, currentUser.RequireUserId());
        db.Set<ApiKey>().Add(key);
        audit.Record("api_key.created", nameof(ApiKey), key.Id, $"Created API key '{key.Name}' acting as {key.Role}");
        await db.SaveChangesAsync(ct);
        return new ApiKeyCreated(key.Id, token);
    }

    public async Task RevokeAsync(Guid apiKeyId, CancellationToken ct)
    {
        currentUser.Require(Permissions.IntegrationsManage);
        var key = await db.Set<ApiKey>().FirstOrDefaultAsync(k => k.Id == apiKeyId, ct) ?? throw new NotFoundException("API key");
        key.Revoke(clock.GetUtcNow());
        audit.Record("api_key.revoked", nameof(ApiKey), key.Id, $"Revoked API key '{key.Name}'");
        await db.SaveChangesAsync(ct);
    }
}

public sealed record ApiKeyIdentity(Guid ApiKeyId, Guid OrganizationId, OrgRole Role, string Name);

/// <summary>Resolves a bearer token to an API key. Runs before any tenant is known, hence IgnoreQueryFilters on a hash lookup.</summary>
public sealed class ApiKeyAuthenticator(IAppDb db, TimeProvider clock) : IScoped
{
    public async Task<ApiKeyIdentity?> AuthenticateAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200 || !token.StartsWith(ApiKey.TokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = Tokens.Hash(token);
        var key = await db.Set<ApiKey>().IgnoreQueryFilters().FirstOrDefaultAsync(k => k.TokenHash == hash, ct);
        if (key is null || !key.IsActive)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        if (key.LastUsedAt is not { } last || now - last > TimeSpan.FromMinutes(5))
        {
            // Throttled bookkeeping write. ExecuteUpdate bypasses the change tracker, so it cannot clash with the request's own unit of work.
            await db.Set<ApiKey>().IgnoreQueryFilters().Where(k => k.Id == key.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAt, now), ct);
        }

        return new ApiKeyIdentity(key.Id, key.OrganizationId, key.Role, key.Name);
    }
}
