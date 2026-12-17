using System.ComponentModel.DataAnnotations;

namespace ShareBook.Api.ViewModels;

public class ConfirmEmailLinkVM
{
    [Required]
    [RegularExpression("^[A-Za-z0-9_-]{43}$")]
    public required string Token { get; set; }
}
