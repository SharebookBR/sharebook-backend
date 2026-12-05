using System;
using System.Collections.Generic;

namespace ShareBook.Api.ViewModels;

public class CommunityWinnersVM
{
    public IList<Guid> UserIds { get; set; } = new List<Guid>();
    public string? Note { get; set; }
}
