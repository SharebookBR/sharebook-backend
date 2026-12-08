using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ShareBook.Api.Middleware;
using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Xunit;

namespace ShareBook.Test.Unit.Helpers;

public class ExceptionHandlerMiddlewareTests
{
    [Fact]
    public async Task BadHttpRequest_ReturnsClientStatusInsteadOf500()
    {
        var middleware = new ExceptionHandlerMiddleware(
            _ => throw CreateBadHttpRequest(StatusCodes.Status408RequestTimeout),
            NullLogger<ExceptionHandlerMiddleware>.Instance);
        var context = new DefaultHttpContext();

        await middleware.Invoke(context);

        Assert.Equal(StatusCodes.Status408RequestTimeout, context.Response.StatusCode);
    }

    [Fact]
    public async Task UnhandledException_ReturnsGenericMessageAndCorrelationId()
    {
        var middleware = new ExceptionHandlerMiddleware(
            _ => throw new InvalidOperationException("unexpected"),
            NullLogger<ExceptionHandlerMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Response.Body = new System.IO.MemoryStream();

        await middleware.Invoke(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.True(context.Response.Headers.TryGetValue("X-Correlation-ID", out var correlationId));

        context.Response.Body.Position = 0;
        var response = await new StreamReader(context.Response.Body).ReadToEndAsync();

        Assert.Contains("correlationId", response, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(correlationId.ToString(), response);
        Assert.DoesNotContain("InvalidOperationException", response);
        Assert.DoesNotContain("unexpected", response);
    }

    // BadHttpRequestException tem construtor internal/protected conforme a versao; usa reflection.
    private static BadHttpRequestException CreateBadHttpRequest(int statusCode)
    {
        return (BadHttpRequestException)Activator.CreateInstance(
            typeof(BadHttpRequestException),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null,
            [ "Reading the request body timed out", statusCode ],
            null)!;
    }
}
