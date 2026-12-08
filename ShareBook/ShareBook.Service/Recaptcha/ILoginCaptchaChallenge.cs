namespace ShareBook.Service.Recaptcha;

public interface ILoginCaptchaChallenge
{
    bool IsRequired(string? email);
    bool RegisterFailure(string? email);
    void Clear(string? email);
}
