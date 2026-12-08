using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;

namespace ShareBook.Api.RateLimiting;

public static class ApiRateLimitPolicies
{
    public const string Register = "api-register";
    public const string Login = "api-login";
    public const string ForgotPassword = "api-forgot-password";
    public const string ContactUs = "api-contact-us";
    public const string ReportCopyright = "api-report-copyright";
    public const string BookCreate = "api-book-create";
    public const string BookCancel = "api-book-cancel";
    public const string ResendEmailConfirmation = "api-resend-email-confirmation";
    public const string ConfirmEmailCode = "api-confirm-email-code";
}

public static class ApiRateLimiting
{
    public static IServiceCollection AddShareBookApiRateLimiting(
        this IServiceCollection services, IConfiguration configuration)
    {
        var opts = configuration.GetSection(ApiRateLimitOptions.SectionName).Get<ApiRateLimitOptions>()
                   ?? new ApiRateLimitOptions();

        services.AddOptions<ApiRateLimitOptions>()
            .Bind(configuration.GetSection(ApiRateLimitOptions.SectionName))
            .Validate(HasValidRules, "ApiRateLimit possui um limite inválido.")
            .ValidateOnStart();

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            o.OnRejected = (ctx, _) =>
            {
                var http = ctx.HttpContext;
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                    http.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds))
                        .ToString(CultureInfo.InvariantCulture);

                var policy = http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;
                http.RequestServices.GetService<ILoggerFactory>()?
                    .CreateLogger("ShareBook.Api.RateLimiting")
                    .LogWarning(
                        "Requisição bloqueada pelo rate limit: {LogsCategory} {Outcome} {Policy} {Path} {Ip} {UserAgent}",
                        RateLimitLogging.ApiCategory, "Blocked", policy, http.Request.Path.Value,
                        ClientIp(http), http.Request.Headers.UserAgent.ToString());
                return ValueTask.CompletedTask;
            };

            AddPolicy(o, ApiRateLimitPolicies.Register, opts.Enabled, opts.Register, byUser: false);
            AddPolicy(o, ApiRateLimitPolicies.Login, opts.Enabled, opts.Login, byUser: false);
            AddPolicy(o, ApiRateLimitPolicies.ForgotPassword, opts.Enabled, opts.ForgotPassword, byUser: false);
            AddPolicy(o, ApiRateLimitPolicies.ContactUs, opts.Enabled, opts.ContactUs, byUser: false);
            AddPolicy(o, ApiRateLimitPolicies.ReportCopyright, opts.Enabled, opts.ReportCopyright, byUser: false);
            AddPolicy(o, ApiRateLimitPolicies.BookCreate, opts.Enabled, opts.BookCreate, byUser: true);
            AddPolicy(o, ApiRateLimitPolicies.BookCancel, opts.Enabled, opts.BookCancel, byUser: true);
            AddPolicy(o, ApiRateLimitPolicies.ResendEmailConfirmation, opts.Enabled, opts.ResendEmailConfirmation, byUser: false);
            AddPolicy(o, ApiRateLimitPolicies.ConfirmEmailCode, opts.Enabled, opts.ConfirmEmailCode, byUser: false);
        });

        return services;
    }

    private static bool HasValidRules(ApiRateLimitOptions options)
        => new[]
        {
            options.Register, options.Login, options.ForgotPassword, options.ForgotPasswordPerEmail,
            options.ContactUs, options.ReportCopyright, options.BookCreate, options.BookCancel,
            options.ResendEmailConfirmation, options.ResendEmailConfirmationPerEmail,
            options.ConfirmEmailCode, options.ConfirmEmailCodePerEmail
        }.All(rule => rule.PermitLimit > 0 && rule.WindowMinutes > 0);

    private static void AddPolicy(
        RateLimiterOptions o, string name, bool enabled, RateLimitRule rule, bool byUser)
    {
        o.AddPolicy(name, http =>
        {
            if (!enabled)
                return RateLimitPartition.GetNoLimiter(name);

            var key = byUser && !string.IsNullOrEmpty(http.User?.Identity?.Name)
                ? $"{name}:u:{http.User.Identity!.Name}"
                : $"{name}:ip:{ClientIp(http)}";

            return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = rule.PermitLimit,
                Window = TimeSpan.FromMinutes(rule.WindowMinutes),
                QueueLimit = 0,
                AutoReplenishment = true
            });
        });
    }

    // IP real vem do UseForwardedHeaders (só de proxies conhecidos). IPv4-mapped é normalizado
    // para não permitir dois "baldes" para o mesmo cliente.
    internal static string ClientIp(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip is null) return "unknown";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip.ToString();
    }
}
