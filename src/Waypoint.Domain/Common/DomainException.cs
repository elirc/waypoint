namespace Waypoint.Domain.Common;

/// <summary>
/// A business rule was violated (illegal state transition, invariant broken).
/// Maps to HTTP 422 and to an error banner in the UI. <see cref="Code"/> is stable and machine readable.
/// </summary>
public class DomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class Guard
{
    public static string NotBlank(string? value, string name, int maxLength = 200)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new DomainException("required", $"{name} is required.");
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new DomainException("too_long", $"{name} must be {maxLength} characters or fewer.");
        }

        return trimmed;
    }

    public static void Against(bool condition, string code, string message)
    {
        if (condition)
        {
            throw new DomainException(code, message);
        }
    }
}
