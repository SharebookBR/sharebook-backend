using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using ShareBook.Domain.Common;
using ShareBook.Domain.Exceptions;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace ShareBook.Api.Middleware;

public class ExceptionHandlerMiddleware(RequestDelegate next, ILogger<ExceptionHandlerMiddleware> logger)
{
    private const string CorrelationIdHeader = "X-Correlation-ID";
    private const string InternalErrorMessage = "Ocorreu um erro interno. Informe o identificador de correlação ao suporte.";
    private const string InvalidInputMessage = "A entrada fornecida não está em um formato válido.";

    private readonly RequestDelegate _next = next;
    private readonly ILogger<ExceptionHandlerMiddleware> _logger = logger;

    public async Task Invoke(HttpContext httpContext)
    {
        try
        {
            await _next(httpContext);
        }
        catch (ShareBookException ex)
        {
            var result = new Result();
            result.Messages.Add(ex.Message);
            var jsonResponse = ToJson(result);

            httpContext.Response.Clear();
            httpContext.Response.StatusCode = (int)ex.ErrorType;
            httpContext.Response.Headers.TryAdd("Content-Type", "application/json");
            await httpContext.Response.WriteAsync(jsonResponse);
        }
        catch (BadHttpRequestException ex)
        {
            // Falha do cliente/rede (corpo incompleto, envio lento demais). Nao e erro da aplicacao.
            _logger.LogWarning("Bad HTTP request on {Path}: {Reason}", httpContext.Request.Path, ex.Message);

            if (httpContext.Response.HasStarted)
                return;

            httpContext.Response.Clear();
            httpContext.Response.StatusCode = ex.StatusCode;
        }
        catch (FormatException ex)
        {
            // Conversões de entrada, como GUIDs recebidos pela rota, não devem virar 500.
            _logger.LogWarning(ex, "Invalid request input on {Path}", httpContext.Request.Path);

            var result = new Result();
            result.Messages.Add(InvalidInputMessage);
            await WriteJsonResponseAsync(httpContext, StatusCodes.Status400BadRequest, result);
        }
        catch (Exception ex)
        {
            var correlationId = httpContext.TraceIdentifier;
            _logger.LogError(ex, "Unhandled exception. CorrelationId: {CorrelationId}", correlationId);

            var result = new Result();
            result.Messages.Add(InternalErrorMessage);
            await WriteJsonResponseAsync(
                httpContext,
                StatusCodes.Status500InternalServerError,
                new { result.Messages, correlationId });
        }
    }

    private async Task WriteJsonResponseAsync(HttpContext httpContext, int statusCode, object response)
    {
        httpContext.Response.Clear();
        httpContext.Response.StatusCode = statusCode;
        httpContext.Response.Headers.TryAdd("Content-Type", "application/json");

        if (statusCode >= StatusCodes.Status500InternalServerError)
            httpContext.Response.Headers.TryAdd(CorrelationIdHeader, httpContext.TraceIdentifier);

        await httpContext.Response.WriteAsync(ToJson(response));
    }

    private string ToJson(Object obj)
    {
        DefaultContractResolver contractResolver = new DefaultContractResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy()
        };

        string json = JsonConvert.SerializeObject(obj, new JsonSerializerSettings
        {
            ContractResolver = contractResolver,
            Formatting = Formatting.Indented
        });

        return json;
    }
}

// Extension method used to add the middleware to the HTTP request pipeline.
public static class ExceptionHandlerMiddlewareExtensions
{
    public static IApplicationBuilder UseExceptionHandlerMiddleware(this IApplicationBuilder builder) => builder.UseMiddleware<ExceptionHandlerMiddleware>();
}
