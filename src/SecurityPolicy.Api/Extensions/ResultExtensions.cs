using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using SecurityPolicy.Api.Security;
using SecurityPolicy.Application.Common;

namespace SecurityPolicy.Api.Extensions;

internal static class ResultExtensions
{
    public static ActionResult Problem(this ControllerBase controller, AppError error)
    {
        int status = error.Kind switch
        {
            ErrorKind.Validation => StatusCodes.Status400BadRequest,
            ErrorKind.NotFound => StatusCodes.Status404NotFound,
            ErrorKind.Conflict => StatusCodes.Status409Conflict,
            ErrorKind.Forbidden => StatusCodes.Status403Forbidden,
            ErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
            ErrorKind.TooLarge => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status503ServiceUnavailable
        };

        ProblemDetails problem = error.Fields is { Count: > 0 }
            ? new ValidationProblemDetails(error.Fields.ToDictionary(pair => pair.Key, pair => pair.Value))
            : new ProblemDetails();
        problem.Status = status;
        problem.Title = error.Message;
        problem.Extensions["code"] = error.Code;
        problem.Extensions["traceId"] = Activity.Current?.Id ?? controller.HttpContext.TraceIdentifier;
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }

    public static ActionResult ToActionResult<T>(this ControllerBase controller, Result<T> result) =>
        result.Succeeded ? controller.Ok(result.Value) : controller.Problem(result.Error!);

    public static ActionResult ToNoContent(this ControllerBase controller, Result result) =>
        result.Succeeded ? controller.NoContent() : controller.Problem(result.Error!);

    public static Guid RequiredUserId(this ControllerBase controller) =>
        Guid.Parse(controller.User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public static Guid RequiredSessionId(this ControllerBase controller) =>
        Guid.Parse(controller.User.FindFirstValue(ApiClaimTypes.SessionId)!);
}
