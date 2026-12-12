using ShareBook.Domain;
using System.Linq;

namespace ShareBook.Repository;

public interface IHomeShowcasePlanRepository
{
    IQueryable<HomeShowcasePlan> Get();
}
