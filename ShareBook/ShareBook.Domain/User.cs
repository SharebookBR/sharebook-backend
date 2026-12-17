using ShareBook.Domain.Common;
using ShareBook.Domain.Enums;
using ShareBook.Helper.Crypto;
using ShareBook.Helper.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ShareBook.Domain;

public class User : BaseEntity
{
    public string Name { get; set; } = string.Empty;
    public string FirstName => Name.ToFirstName();
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string PasswordSalt { get; set; } = string.Empty;
    public string? HashCodePassword { get; set; }
    public DateTime HashCodePasswordExpiryDate { get; set; }
    public bool EmailConfirmed { get; set; } = true;
    public string? EmailConfirmationToken { get; set; }
    public string? EmailConfirmationLinkToken { get; set; }
    public DateTime? EmailConfirmationExpiresAt { get; set; }
    public DateTime LastLogin { get; set; } = DateTime.UtcNow;
    public string? Linkedin { get; set; }
    public string? Instagram { get; set; }
    public string? Phone { get; set; }
    public Profile Profile { get; set; } = Profile.User;
    public bool Active { get; set; } = true;
    public bool AllowSendingEmail { get; set; } = true;
    public virtual Address? Address { get; set; }
    public virtual ICollection<BookUser> BookUsers { get; set; } = new List<BookUser>();
    public virtual ICollection<Book> BooksDonated { get; set; } = new List<Book>();
    public virtual ICollection<AccessHistory> Visitors { get; set; } = new List<AccessHistory>();

    public string? ParentEmail { get; set; }
    public string? ParentHashCodeAproval { get; set; }
    public bool ParentAproved { get; set; } = true;


    public bool PasswordIsStrong()
    {
        Regex rgx = new Regex(@"(?=.*[a-z])(?=.*[A-Z])(?=.*[0-9])(?=.*[^a-zA-Z0-9])[A-Za-z0-9\d$@$!%_*_?&#.,-_:;]{8,}");
        if (string.IsNullOrEmpty(Password) || !rgx.IsMatch(Password)) return false;

        return true;
    }

    public User Cleanup()
    {
        this.Password = string.Empty;
        this.PasswordSalt = string.Empty;
        return this;
    }

    public void GenerateHashCodePassword()
    {
        this.HashCodePassword = Guid.NewGuid().ToString();
        this.HashCodePasswordExpiryDate = DateTime.UtcNow.AddDays(1);
    }

    public bool HashCodePasswordIsValid(string hashCodePassword)
         => hashCodePassword == this.HashCodePassword
            && (this.HashCodePasswordExpiryDate.Date == DateTime.UtcNow.AddDays(1).Date
               || this.HashCodePasswordExpiryDate.Date == DateTime.UtcNow.Date);

    /// <summary>
    /// Gera as duas alternativas da confirmação: o código de seis dígitos e o link de uso único.
    /// Apenas hashes são persistidos; o token do link só existe enquanto o e-mail é composto.
    /// </summary>
    public EmailConfirmationTokens GenerateEmailConfirmationTokens(DateTime expiresAt)
    {
        EmailConfirmed = false;
        var code = System.Security.Cryptography.RandomNumberGenerator
            .GetInt32(0, 1_000_000)
            .ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var linkToken = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        EmailConfirmationToken = HashEmailConfirmationCode(code);
        EmailConfirmationLinkToken = HashEmailConfirmationLinkToken(linkToken);
        EmailConfirmationExpiresAt = expiresAt;
        return new EmailConfirmationTokens(code, linkToken);
    }

    /// <summary>
    /// Mantido para os chamadores que só precisam apresentar o código.
    /// </summary>
    public string GenerateEmailConfirmationCode(DateTime expiresAt)
        => GenerateEmailConfirmationTokens(expiresAt).Code;

    public bool EmailConfirmationCodeIsValid(string code, DateTime now)
        => !EmailConfirmed
           && !string.IsNullOrWhiteSpace(EmailConfirmationToken)
           && code?.Length == 6
           && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
               System.Text.Encoding.UTF8.GetBytes(EmailConfirmationToken),
               System.Text.Encoding.UTF8.GetBytes(HashEmailConfirmationCode(code)))
           && EmailConfirmationExpiresAt.HasValue
           && EmailConfirmationExpiresAt.Value > now;

    public bool EmailConfirmationLinkIsValid(string linkToken, DateTime now)
        => !EmailConfirmed
           && !string.IsNullOrWhiteSpace(EmailConfirmationLinkToken)
           && IsExpectedLinkToken(linkToken)
           && EmailConfirmationExpiresAt.HasValue
           && EmailConfirmationExpiresAt.Value > now;

    public void ConfirmEmail()
    {
        EmailConfirmed = true;
        EmailConfirmationToken = null;
        EmailConfirmationLinkToken = null;
        EmailConfirmationExpiresAt = null;
    }

    private static string HashEmailConfirmationCode(string code)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(code)));

    public static string HashEmailConfirmationLinkToken(string linkToken)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(linkToken)));

    private bool IsExpectedLinkToken(string linkToken)
        => !string.IsNullOrWhiteSpace(linkToken)
           && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
               System.Text.Encoding.UTF8.GetBytes(EmailConfirmationLinkToken!),
               System.Text.Encoding.UTF8.GetBytes(HashEmailConfirmationLinkToken(linkToken)));

    public void Change(string email, string name, string? linkedin, string? instagram, string? phone, bool AllowSendingEmail)
    {
        this.Email = email;
        this.Name = name;
        this.Linkedin = linkedin;
        this.Instagram = instagram;
        this.Phone = phone;
        this.AllowSendingEmail = AllowSendingEmail;
    }

    public void ChangeAddress(Address address)
    {
        var AddressIdCopy = this.Address!.Id;
        this.Address = address;

        this.Address.UserId = Id;
        this.Address.Id = AddressIdCopy;
    }

    public void ChangePassword(string password)
    {
        this.Password = password;
    }

    public bool IsBruteForceLogin()
    {
        var refDate = DateTime.UtcNow.AddSeconds(-30);
        return LastLogin > refDate;
    }

    public string Location() => Address!.City + "-" + Address.State;

    public int TotalBooksWon() => BookUsers.Count(b => b.Status.IsWinner());

    public int TotalBooksDonated() => BooksDonated.Count(b => b.Status == BookStatus.WaitingSend || b.Status == BookStatus.Sent || b.Status == BookStatus.Received);

    // TODO: precisamos do lazy load pra esse método ser mais confiável.
    public bool HasAbandonedDonation(int maxLateDonationDays = 15)
    {
        if (BooksDonated == null) return false;
        var now = DateTime.UtcNow;
        return BooksDonated.Any(b => b.Status == BookStatus.AwaitingDonorDecision && b.ChooseDate.HasValue && (now - b.ChooseDate.Value).Days > maxLateDonationDays);
    }

    public void Anonymize()
    {
        Name = "USUÁRIO ANONIMIZADO";
        Email = "anonimizado_" + DateTime.UtcNow.ToFileTime() + "@sharebook.com.br";
        Active = false;
        AllowSendingEmail = false;
        Linkedin = null;
        Instagram = null;
        Phone = null;
        ParentEmail = null;

        Address!.City = null;
        Address.Complement = null;
        Address.Country = null;
        Address.Neighborhood = null;
        Address.Number = null;
        Address.PostalCode = null;
        Address.State = null;
        Address.Street = null;

    }
}

public sealed record EmailConfirmationTokens(string Code, string LinkToken);
