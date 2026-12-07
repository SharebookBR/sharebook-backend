using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ShareBook.Domain.Common;
using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace ShareBook.Service.Recaptcha;

public class RecaptchaService(HttpClient httpClient, IConfiguration configuration, ILogger<RecaptchaService> logger) : IRecaptchaService
{
    public const string SecretKeyConfig = "Recaptcha:SecretKey";
    private const string VerifyUrl = "https://www.google.com/recaptcha/api/siteverify";
    private const string InvalidMessage = "RecaptchaReactive está inválido!";

    public async Task<Result> ValidateAsync(string recaptcha)
    {
        var result = new Result();

        if (string.IsNullOrWhiteSpace(recaptcha) || recaptcha.Length <= 100)
        {
            result.Messages.Add(InvalidMessage);
            return result;
        }

        var secret = configuration[SecretKeyConfig];
        if (string.IsNullOrWhiteSpace(secret))
        {
            // Sem segredo configurado a verificação real é impossível. Mantém o comportamento
            // antigo (não derruba cadastro em produção), mas deixa o buraco explícito no log.
            logger.LogWarning("Recaptcha:SecretKey não configurada. Token NÃO foi verificado no Google, só o tamanho.");
            return result;
        }

        try
        {
            using var response = await httpClient.PostAsync(VerifyUrl, new FormUrlEncodedContent(new[]
            {
                new System.Collections.Generic.KeyValuePair<string, string>("secret", secret),
                new System.Collections.Generic.KeyValuePair<string, string>("response", recaptcha),
            }));

            var body = response.IsSuccessStatusCode
                ? await response.Content.ReadFromJsonAsync<SiteVerifyResponse>()
                : null;

            if (body is null)
            {
                logger.LogError("Falha ao consultar o siteverify do reCAPTCHA: HTTP {StatusCode}", (int)response.StatusCode);
                result.Messages.Add("Não foi possível validar o reCAPTCHA agora. Tente novamente em instantes.");
                return result;
            }

            if (!body.Success)
            {
                logger.LogWarning("reCAPTCHA rejeitado pelo Google: {Errors}", string.Join(",", body.ErrorCodes ?? []));
                result.Messages.Add(InvalidMessage);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            // Fail closed: se não dá para verificar, não deixa passar.
            logger.LogError(ex, "Erro ao validar reCAPTCHA no Google.");
            result.Messages.Add("Não foi possível validar o reCAPTCHA agora. Tente novamente em instantes.");
        }

        return result;
    }

    private sealed class SiteVerifyResponse
    {
        [JsonPropertyName("success")] public bool Success { get; set; }
        [JsonPropertyName("error-codes")] public string[]? ErrorCodes { get; set; }
    }
}
