using System.ComponentModel.DataAnnotations;

namespace ShareBook.Api.ViewModels;

public class ConfirmEmailVM
{
    [Required]
    [EmailAddress]
    public required string Email { get; set; }

    [Required]
    [RegularExpression("^[0-9]{6}$")]
    public required string Code { get; set; }
}
