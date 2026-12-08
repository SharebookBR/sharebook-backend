namespace ShareBook.Api.RateLimiting;

public sealed class RateLimitRule
{
    public int PermitLimit { get; set; }
    public int WindowMinutes { get; set; }
}

/// <summary>
/// Limites anti-automação dos endpoints sensíveis. Configuráveis em "ApiRateLimit" no appsettings
/// (ajuste sem mexer em código). Os defaults valem se a seção estiver ausente.
/// </summary>
public sealed class ApiRateLimitOptions
{
    public const string SectionName = "ApiRateLimit";

    public bool Enabled { get; set; } = true;

    // Por IP (endpoints anônimos).
    public RateLimitRule Register { get; set; } = new() { PermitLimit = 10, WindowMinutes = 60 };
    public RateLimitRule Login { get; set; } = new() { PermitLimit = 20, WindowMinutes = 15 };
    public RateLimitRule ForgotPassword { get; set; } = new() { PermitLimit = 5, WindowMinutes = 60 };
    // Limite complementar por identificador de e-mail normalizado e hasheado.
    // Impede spray distribuído de recuperação sem reter o endereço no cache/log.
    public RateLimitRule ForgotPasswordPerEmail { get; set; } = new() { PermitLimit = 3, WindowMinutes = 60 };
    public RateLimitRule ContactUs { get; set; } = new() { PermitLimit = 3, WindowMinutes = 60 };
    public RateLimitRule ReportCopyright { get; set; } = new() { PermitLimit = 3, WindowMinutes = 60 };

    // Por usuário autenticado (cai para IP se não houver usuário).
    public RateLimitRule BookCreate { get; set; } = new() { PermitLimit = 10, WindowMinutes = 1440 };
    public RateLimitRule BookCancel { get; set; } = new() { PermitLimit = 20, WindowMinutes = 60 };
    // Reenvio é público porque a conta ainda não pode entrar; limite complementar usa hash do e-mail.
    public RateLimitRule ResendEmailConfirmation { get; set; } = new() { PermitLimit = 3, WindowMinutes = 60 };
    public RateLimitRule ResendEmailConfirmationPerEmail { get; set; } = new() { PermitLimit = 3, WindowMinutes = 60 };
    // Tentativas de código são curtas para tornar inviável adivinhar 6 dígitos.
    public RateLimitRule ConfirmEmailCode { get; set; } = new() { PermitLimit = 8, WindowMinutes = 10 };
    public RateLimitRule ConfirmEmailCodePerEmail { get; set; } = new() { PermitLimit = 8, WindowMinutes = 10 };
}
