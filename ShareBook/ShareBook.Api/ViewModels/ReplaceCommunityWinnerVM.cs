using System;

namespace ShareBook.Api.ViewModels;

public class ReplaceCommunityWinnerVM
{
    public Guid PreviousUserId { get; set; }
    public Guid ReplacementUserId { get; set; }
    public string? Note { get; set; }
}
