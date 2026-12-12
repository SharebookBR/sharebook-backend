using ShareBook.Domain.Common;
using System;

namespace ShareBook.Domain;

public class HomeShowcasePlan : BaseEntity
{
    public DateOnly WeekStart { get; set; }

    public Guid CategoryId { get; set; }

    public Category Category { get; set; } = null!;
}
