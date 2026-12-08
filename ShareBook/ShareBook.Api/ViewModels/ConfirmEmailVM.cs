using System.ComponentModel.DataAnnotations;

namespace ShareBook.Api.ViewModels;

public class ConfirmEmailVM
{
    [Required]
    public required string Token { get; set; }
}
