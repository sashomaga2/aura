namespace AuraMarket.Retrieval.Exceptions;

/// <summary>
/// Raised when a policy query request fails input validation (maps to HTTP 400 ProblemDetails).
/// </summary>
public sealed class QueryValidationException : Exception
{
    public IReadOnlyDictionary<string, string[]> Errors { get; }

    public QueryValidationException(string message)
        : base(message)
    {
        Errors = new Dictionary<string, string[]>();
    }

    public QueryValidationException(string field, string errorMessage)
        : base(errorMessage)
    {
        Errors = new Dictionary<string, string[]>
        {
            [field] = [errorMessage]
        };
    }

    public QueryValidationException(string message, IReadOnlyDictionary<string, string[]> errors)
        : base(message)
    {
        Errors = errors;
    }
}
