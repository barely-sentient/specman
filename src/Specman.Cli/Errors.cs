using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Specman.Core;
using Specman.Core.Ai;

namespace Specman.Cli;

/// <summary>Maps domain exceptions to RFC 9457 ProblemDetails (see Savo dotnet-http errors guide).</summary>
public sealed class SpecmanExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        var traceId = context.TraceIdentifier;
        IResult result = exception switch
        {
            SpecificationValidationException v => Results.ValidationProblem(
                v.Errors.ToDictionary(e => e.Key, e => e.Value.ToArray()),
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }),
            SpecNotFoundException n => Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Not found",
                detail: n.Message,
                type: "urn:specman:not-found",
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }),
            AiNotConfiguredException a => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "AI provider not configured",
                detail: a.Message,
                type: "urn:specman:ai-not-configured",
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }),
            AiProviderException a => Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "AI provider error",
                detail: a.Message,
                type: "urn:specman:ai-provider-error",
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }),
            JsonException => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Malformed request",
                detail: "The request body was not valid JSON.",
                type: "urn:specman:bad-json",
                extensions: new Dictionary<string, object?> { ["traceId"] = traceId }),
            _ => null!,
        };
        if (result is null) return false;
        await result.ExecuteAsync(context);
        return true;
    }
}
