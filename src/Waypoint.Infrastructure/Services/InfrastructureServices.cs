using System.Net.Mail;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;

namespace Waypoint.Infrastructure.Services;

/// <summary>Scoped holder of "which tenant is this unit of work for". Web requests inherit it from the signed-in user.</summary>
public sealed class TenantContext(ICurrentUser currentUser) : ITenantContext
{
    private Guid? _pinned;

    public Guid? OrganizationId => _pinned ?? (currentUser.IsAuthenticated ? currentUser.OrganizationId : null);

    public IDisposable Use(Guid organizationId)
    {
        var previous = _pinned;
        _pinned = organizationId;
        return new Restore(() => _pinned = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

/// <summary>PBKDF2 (ASP.NET Core Identity's format: versioned, salted, upgradeable). We reuse the hasher, not the whole Identity stack.</summary>
public sealed class Pbkdf2PasswordHasher : IPasswordHasher
{
    private static readonly PasswordHasher<User> Hasher = new();

    public string Hash(string password) => Hasher.HashPassword(null!, password);

    public bool Verify(string hash, string password)
    {
        try
        {
            return Hasher.VerifyHashedPassword(null!, hash, password) != PasswordVerificationResult.Failed;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public sealed class AppOptions
{
    /// <summary>Public origin used in emails and webhooks, e.g. https://app.example.com (no trailing slash).</summary>
    public string BaseUrl { get; set; } = "http://localhost:5080";
}

public sealed class EmailOptions
{
    public string From { get; set; } = "Waypoint <no-reply@waypoint.test>";

    /// <summary>Leave empty to log emails instead of sending them (development default).</summary>
    public string? SmtpHost { get; set; }

    public int SmtpPort { get; set; } = 587;

    public string? SmtpUser { get; set; }

    public string? SmtpPassword { get; set; }
}

/// <summary>Sends through SMTP when configured; otherwise logs the message so local flows stay testable without a mail server.</summary>
public sealed class EmailSender(IOptions<EmailOptions> emailOptions, IOptions<AppOptions> appOptions, ILogger<EmailSender> logger) : IEmailSender
{
    public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        var options = emailOptions.Value;
        var body = message.TextBody.Replace("{baseUrl}", appOptions.Value.BaseUrl.TrimEnd('/'), StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(options.SmtpHost))
        {
            // Recipient and subject only: bodies carry single-use links (invitations) that are credentials, and logs are
            // read by more people, kept longer and copied further than mailboxes (review finding F5).
            logger.LogInformation("Email not sent (SMTP not configured) to {To}: {Subject}", message.To, message.Subject);
            return;
        }

        try
        {
            using var client = new SmtpClient(options.SmtpHost, options.SmtpPort) { EnableSsl = true };
            if (!string.IsNullOrEmpty(options.SmtpUser))
            {
                client.Credentials = new System.Net.NetworkCredential(options.SmtpUser, options.SmtpPassword);
            }

            using var mail = new MailMessage(options.From, message.To, message.Subject, body);
            await client.SendMailAsync(mail, ct);
        }
        catch (Exception ex) when (ex is SmtpException or InvalidOperationException or FormatException)
        {
            // Email is best-effort: the in-app notification or the on-screen link is the source of truth.
            logger.LogError(ex, "Failed to send email to {To}: {Subject}", message.To, message.Subject);
        }
    }
}

public sealed class StorageOptions
{
    public string RootPath { get; set; } = "App_Data/files";
}

/// <summary>
/// Disk-backed file store. Swap for S3/Azure Blob by implementing <see cref="IFileStorage"/>; callers only see the port.
/// Keys are generated here — user-supplied names never become paths.
/// </summary>
public sealed class LocalFileStorage(IOptions<StorageOptions> options, IAppDb db, ITenantContext tenant, ICurrentUser currentUser) : IFileStorage
{
    public async Task<StoredFile> SaveAsync(Stream content, string fileName, string contentType, string purpose, Guid? ownerWorkerId, string requiredPermission, CancellationToken ct = default)
    {
        var organizationId = tenant.OrganizationId ?? throw new InvalidOperationException("File uploads need a tenant.");
        var key = $"{organizationId:N}/{Guid.CreateVersion7():N}";
        var path = PathFor(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        long size = 0;
        var header = new byte[8];
        var headerLength = 0;
        try
        {
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    if (headerLength < header.Length)
                    {
                        var take = Math.Min(header.Length - headerLength, read);
                        Array.Copy(buffer, 0, header, headerLength, take);
                        headerLength += take;
                    }

                    size += read;
                    if (size > StoredFile.MaxBytes)
                    {
                        throw new DomainException("file_too_large", "Files can be at most 10 MB.");
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            if (!ContentMatches(contentType, header.AsSpan(0, headerLength)))
            {
                throw new DomainException("file_type_mismatch", "The file's content does not match its type.");
            }

            var file = StoredFile.Create(organizationId, fileName, contentType, size, key, purpose, ownerWorkerId, requiredPermission, currentUser.UserId);
            db.Set<StoredFile>().Add(file);
            return file;
        }
        catch
        {
            File.Delete(path);
            throw;
        }
    }

    public Task<Stream> OpenReadAsync(StoredFile file, CancellationToken ct = default) =>
        Task.FromResult<Stream>(new FileStream(PathFor(file.StorageKey), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true));

    private string PathFor(string key)
    {
        var root = Path.GetFullPath(options.Value.RootPath);
        var full = Path.GetFullPath(Path.Combine(root, key));
        if (!full.StartsWith(root, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Storage key escapes the storage root.");
        }

        return full;
    }

    /// <summary>Cheap magic-number check so a renamed executable cannot pose as a PDF or an image.</summary>
    private static bool ContentMatches(string contentType, ReadOnlySpan<byte> header) => contentType.ToLowerInvariant() switch
    {
        "application/pdf" => header.StartsWith("%PDF"u8),
        "image/png" => header.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47 }),
        "image/jpeg" => header.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }),
        _ => true,
    };
}
