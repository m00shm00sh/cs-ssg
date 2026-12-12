using System.Diagnostics;

using Microsoft.AspNetCore.Diagnostics;

namespace CsSsg.Src.Exceptions;

internal class ExceptionHandler(ILogger<ExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken token)
    {
        var traceId = Activity.Current?.TraceId.ToHexString();
        logger.LogError("An exception occurred: trace_id={traceId} <{excType}> {excMsg}", traceId,
            exception.GetType(), exception.Message);
        
        var status = 500;
        var message = "Server error";
        if (exception is ArgumentException)
        {
            status = 400;
            message = "Bad Request";
        }
        context.Response.StatusCode = status;
        await context.Response.WriteAsync(message, token);
        return true;
    }
    
}