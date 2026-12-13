using System.Text.Json;
using System.Text.RegularExpressions;
using AuraMarket.Contracts;
using AuraMarket.Governance.Exceptions;
using AuraMarket.Retrieval.Exceptions;

namespace AuraMarket.Api.Middleware;

/// <summary>
/// Translates domain exceptions and JSON/route binding failures into RFC 7807 <c>ProblemDetails</c> responses.
/// </summary>
public sealed partial class ExceptionMappingMiddleware(
    RequestDelegate next,
    ILogger<ExceptionMappingMiddleware> logger)
{
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));
    private readonly ILogger<ExceptionMappingMiddleware> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            await MapExceptionAsync(context, ex);
        }
    }

    private async Task MapExceptionAsync(HttpContext context, Exception ex)
    {
        switch (ex)
        {
            case ValidationException validationEx:
                await WriteValidationErrorsAsync(context, validationEx.Errors, validationEx.Message);
                break;

            case QueryValidationException queryValidationEx:
                await WriteValidationErrorsAsync(context, queryValidationEx.Errors, queryValidationEx.Message);
                break;

            case BadHttpRequestException badRequestEx:
            {
                var (errors, detail) = ExtractBindingErrors(badRequestEx);
                await WriteValidationProblemAsync(context, errors, detail);
                break;
            }

            case ForbiddenException forbiddenEx:
                await WriteProblemAsync(
                    context,
                    StatusCodes.Status403Forbidden,
                    ProblemDetailsConstants.ForbiddenErrorType,
                    "Forbidden",
                    forbiddenEx.Message);
                break;

            case NotFoundException notFoundEx:
                await WriteProblemAsync(
                    context,
                    StatusCodes.Status404NotFound,
                    ProblemDetailsConstants.NotFoundErrorType,
                    "Resource not found",
                    notFoundEx.Message);
                break;

            case ConflictException conflictEx:
                await WriteProblemAsync(
                    context,
                    StatusCodes.Status409Conflict,
                    ProblemDetailsConstants.ConflictErrorType,
                    "Conflict",
                    conflictEx.Message);
                break;

            default:
                _logger.LogError(ex, "Unhandled exception while processing {Method} {Path}", context.Request.Method, context.Request.Path);
                await WriteProblemAsync(
                    context,
                    StatusCodes.Status500InternalServerError,
                    type: null,
                    "Internal server error",
                    "An unexpected error occurred while processing the request.");
                break;
        }
    }

    private static Task WriteValidationErrorsAsync(
        HttpContext context,
        IReadOnlyDictionary<string, string[]> sourceErrors,
        string detail)
    {
        var errors = sourceErrors.Count > 0
            ? new Dictionary<string, string[]>(sourceErrors, StringComparer.Ordinal)
            : new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["request"] = [detail]
            };

        return WriteValidationProblemAsync(context, errors, detail);
    }

    private static Task WriteValidationProblemAsync(
        HttpContext context,
        IDictionary<string, string[]> errors,
        string detail) =>
        Results.ValidationProblem(
                errors,
                detail: detail,
                statusCode: StatusCodes.Status400BadRequest,
                title: "Validation failed",
                type: ProblemDetailsConstants.ValidationErrorType)
            .ExecuteAsync(context);

    private static Task WriteProblemAsync(
        HttpContext context,
        int statusCode,
        string? type,
        string title,
        string detail) =>
        Results.Problem(
                title: title,
                detail: detail,
                statusCode: statusCode,
                type: type)
            .ExecuteAsync(context);

    private static (Dictionary<string, string[]> Errors, string Detail) ExtractBindingErrors(BadHttpRequestException ex)
    {
        var jsonEx = FindInnerJsonException(ex);
        if (jsonEx is not null)
        {
            var field = NormalizeJsonPathField(jsonEx.Path);
            var message = string.Equals(field, "policyType", StringComparison.OrdinalIgnoreCase)
                ? "Unsupported or invalid policyType. Allowed values: Return, Warranty, Fulfillment."
                : $"Invalid JSON value for '{field}'.";

            return (
                new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    [field] = [message]
                },
                message);
        }

        var paramMatch = ParameterNameRegex().Match(ex.Message);
        var key = paramMatch.Success ? ToCamelCase(paramMatch.Groups["name"].Value) : "request";
        var detail = string.IsNullOrWhiteSpace(ex.Message) ? "The request payload or parameters are invalid." : ex.Message;

        return (
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                [key] = [detail]
            },
            detail);
    }

    private static JsonException? FindInnerJsonException(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is JsonException jsonEx)
            {
                return jsonEx;
            }
        }

        return null;
    }

    private static string NormalizeJsonPathField(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "body";
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith("$.", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }
        else if (trimmed.StartsWith("$", StringComparison.Ordinal))
        {
            trimmed = trimmed[1..];
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "body";
        }

        var dotIndex = trimmed.LastIndexOf('.');
        var segment = dotIndex >= 0 ? trimmed[(dotIndex + 1)..] : trimmed;
        var bracketIndex = segment.IndexOf('[');
        if (bracketIndex > 0)
        {
            segment = segment[..bracketIndex];
        }

        return string.IsNullOrWhiteSpace(segment) ? "body" : ToCamelCase(segment);
    }

    private static string ToCamelCase(string value)
    {
        if (string.IsNullOrEmpty(value) || char.IsLower(value[0]))
        {
            return value;
        }

        return char.ToLowerInvariant(value[0]) + value[1..];
    }

    [GeneratedRegex(@"Failed to bind parameter ""[^""]+ (?<name>[A-Za-z_][A-Za-z0-9_]*)""")]
    private static partial Regex ParameterNameRegex();
}
