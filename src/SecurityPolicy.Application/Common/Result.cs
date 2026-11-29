using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Application.Common;

public enum ErrorKind
{
    Validation,
    NotFound,
    Conflict,
    Forbidden,
    Unauthorized,
    Unavailable,
    TooLarge
}

/// <summary>A safe, user-presentable failure. Messages must never contain secrets or internal detail.</summary>
public sealed record AppError(
    ErrorKind Kind,
    string Code,
    string Message,
    IReadOnlyDictionary<string, string[]>? Fields = null);

public class Result
{
    protected Result(AppError? error) => Error = error;

    public AppError? Error { get; }
    public bool Succeeded => Error is null;

    public static Result Success() => new(null);
    public static Result Failure(AppError error) => new(error);

    public static implicit operator Result(AppError error) => new(error);
}

public sealed class Result<T> : Result
{
    private readonly T? value;

    private Result(T value) : base(null) => this.value = value;
    private Result(AppError error) : base(error) { }

    public T Value => Succeeded ? value! : throw new InvalidOperationException("A failed result has no value.");

    public static Result<T> Success(T value) => new(value);
    public static new Result<T> Failure(AppError error) => new(error);

    public static implicit operator Result<T>(T value) => new(value);
    public static implicit operator Result<T>(AppError error) => new(error);
}

public static class Errors
{
    public static AppError Validation(string message, string? field = null) =>
        new(ErrorKind.Validation, ErrorCodes.Validation, message,
            field is null ? null : new Dictionary<string, string[]> { [field] = [message] });

    public static AppError Validation(IReadOnlyDictionary<string, string[]> fields, string message = "One or more values are invalid.") =>
        new(ErrorKind.Validation, ErrorCodes.Validation, message, fields);

    public static AppError NotFound(string what) =>
        new(ErrorKind.NotFound, ErrorCodes.NotFound, $"The requested {what} was not found.");

    public static AppError Conflict(string message, string code = ErrorCodes.Conflict) =>
        new(ErrorKind.Conflict, code, message);

    public static AppError Forbidden(string message = "You do not have permission to perform this action.") =>
        new(ErrorKind.Forbidden, ErrorCodes.Forbidden, message);
}

public static class Paging
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    public static (int Page, int PageSize) Normalize(int? page, int? pageSize) =>
        (Math.Max(1, page ?? 1), Math.Clamp(pageSize ?? DefaultPageSize, 1, MaxPageSize));

    public static bool IsDescending(string? direction) =>
        string.Equals(direction, "desc", StringComparison.OrdinalIgnoreCase);

    /// <summary>Normalises a free-text search term for case-insensitive matching.</summary>
    public static string? SearchTerm(string? search)
    {
        string trimmed = (search ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return (trimmed.Length > 100 ? trimmed[..100] : trimmed).ToUpperInvariant();
    }
}
