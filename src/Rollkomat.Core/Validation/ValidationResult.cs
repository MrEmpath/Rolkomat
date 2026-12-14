namespace Rollkomat.Core.Validation;

/// <summary>
/// Represents the outcome of validating external or user-provided input.
/// </summary>
public sealed class ValidationResult
{
    private ValidationResult(IReadOnlyList<string> errors)
    {
        Errors = errors;
    }

    /// <summary>
    /// True when no validation errors were found.
    /// </summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>
    /// Human-readable validation failure messages safe to display in the UI.
    /// </summary>
    public IReadOnlyList<string> Errors { get; }

    /// <summary>
    /// Creates a successful validation result with no errors.
    /// </summary>
    public static ValidationResult Success() => new(Array.Empty<string>());

    /// <summary>
    /// Creates a failed validation result containing one or more messages.
    /// </summary>
    public static ValidationResult Failure(IReadOnlyList<string> errors)
    {
        if (errors is null || errors.Count == 0)
        {
            throw new ArgumentException("At least one validation error is required for a failure result.", nameof(errors));
        }

        return new ValidationResult(errors);
    }
}
