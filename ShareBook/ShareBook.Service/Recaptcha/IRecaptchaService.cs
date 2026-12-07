using ShareBook.Domain.Common;
using System.Threading.Tasks;

namespace ShareBook.Service.Recaptcha;

public interface IRecaptchaService
{
    /// <summary>
    /// Valida o token do reCAPTCHA (v2) enviado pelo cliente.
    /// Com "Recaptcha:SecretKey" configurado, confirma no Google (siteverify) e bloqueia se falhar.
    /// Sem a chave, cai na checagem antiga de formato (só tamanho) e registra aviso.
    /// </summary>
    Task<Result> ValidateAsync(string recaptcha);
}
