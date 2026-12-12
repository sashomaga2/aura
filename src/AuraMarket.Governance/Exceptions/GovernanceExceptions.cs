namespace AuraMarket.Governance.Exceptions;

/// <summary>
/// Base class for domain errors mapped to HTTP ProblemDetails responses by the API layer.
/// </summary>
public abstract class GovernanceException : Exception
{
    protected GovernanceException(string message)
        : base(message)
    {
    }

    protected GovernanceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when request or domain input fails validation (maps to HTTP 400).
/// </summary>
public sealed class ValidationException : GovernanceException
{
    public IReadOnlyDictionary<string, string[]> Errors { get; }

    public ValidationException(string message)
        : base(message)
    {
        Errors = new Dictionary<string, string[]>();
    }

    public ValidationException(string field, string errorMessage)
        : base(errorMessage)
    {
        Errors = new Dictionary<string, string[]>
        {
            [field] = [errorMessage]
        };
    }

    public ValidationException(string message, IReadOnlyDictionary<string, string[]> errors)
        : base(message)
    {
        Errors = errors;
    }
}

/// <summary>
/// Raised on illegal state transitions, immutability violations, or unique/concurrency conflicts (maps to HTTP 409).
/// </summary>
public sealed class ConflictException : GovernanceException
{
    public ConflictException(string message)
        : base(message)
    {
    }

    public ConflictException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when an actor is not permitted to perform a governance action, including four-eyes violations (maps to HTTP 403).
/// </summary>
public sealed class ForbiddenException : GovernanceException
{
    public ForbiddenException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Raised when a referenced policy or version does not exist (maps to HTTP 404).
/// </summary>
public sealed class NotFoundException : GovernanceException
{
    public NotFoundException(string message)
        : base(message)
    {
    }
}
