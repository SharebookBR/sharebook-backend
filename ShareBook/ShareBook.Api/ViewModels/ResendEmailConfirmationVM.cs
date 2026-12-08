using System.ComponentModel.DataAnnotations;

namespace ShareBook.Api.ViewModels;

public class ResendEmailConfirmationVM
{
    [Required]
    [EmailAddress]
    public required string Email { get; set; }
}
