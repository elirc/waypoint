using System.Text.RegularExpressions;

namespace Waypoint.Application.Common;

/// <summary>Base for expected, user-facing failures. The API maps each subtype to a status code; pages show the message.</summary>
public abstract class AppException(string message) : Exception(message);

/// <summary>404. Also thrown for rows in another tenant: we never reveal that a foreign id exists.</summary>
public sealed class NotFoundException(string what) : AppException($"{what} was not found.");

/// <summary>403.</summary>
public sealed class ForbiddenException(string message) : AppException(message);

/// <summary>409 — the request conflicts with current state (duplicate, stale version, already processed).</summary>
public sealed class ConflictException(string message) : AppException(message);

/// <summary>Recognises "another request got there first" from the database, provider-neutrally (SQLSTATE codes).</summary>
public static class DatabaseRaces
{
    /// <summary>23505 unique_violation, 40P01 deadlock_detected, 40001 serialization_failure.</summary>
    public static bool IsLostRace(Exception exception) =>
        exception is Microsoft.EntityFrameworkCore.DbUpdateException and not Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException
        && exception.InnerException is System.Data.Common.DbException { SqlState: "23505" or "40P01" or "40001" };

    public const string Message = "Someone else made a conflicting change at the same moment. Reload the page and try again.";
}

/// <summary>400 with per-field messages. Field keys are camelCase property names of the command.</summary>
public sealed class ValidationException(IReadOnlyDictionary<string, string[]> errors)
    : AppException("Please fix the highlighted fields.")
{
    public IReadOnlyDictionary<string, string[]> Errors { get; } = errors;
}

/// <summary>
/// Collects field errors and throws once, so the user sees every problem at the same time.
/// Validation lives in the use case (not the UI) so the API and the pages can never disagree.
/// </summary>
public sealed partial class Validator
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

    public bool IsValid => _errors.Count == 0;

    public Validator Add(string field, string message)
    {
        if (!_errors.TryGetValue(field, out var list))
        {
            _errors[field] = list = [];
        }

        list.Add(message);
        return this;
    }

    public Validator Must(bool condition, string field, string message) => condition ? this : Add(field, message);

    public Validator Required(string? value, string field, string label, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Add(field, $"{label} is required.");
        }

        return value.Trim().Length > maxLength ? Add(field, $"{label} must be {maxLength} characters or fewer.") : this;
    }

    public Validator MaxLength(string? value, string field, string label, int maxLength) =>
        value is not null && value.Length > maxLength ? Add(field, $"{label} must be {maxLength} characters or fewer.") : this;

    public Validator Email(string? value, string field, string label = "Email")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return Add(field, $"{label} is required.");
        }

        return value.Length > 254 || !EmailShape().IsMatch(value.Trim()) ? Add(field, "Enter a valid email address.") : this;
    }

    public Validator Password(string? value, string field)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 10)
        {
            return Add(field, "Use at least 10 characters.");
        }

        return value.Length > 128 ? Add(field, "Use 128 characters or fewer.") : this;
    }

    public void ThrowIfInvalid()
    {
        if (!IsValid)
        {
            throw new ValidationException(_errors.ToDictionary(e => e.Key, e => e.Value.ToArray(), StringComparer.Ordinal));
        }
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 250)]
    private static partial Regex EmailShape();
}
