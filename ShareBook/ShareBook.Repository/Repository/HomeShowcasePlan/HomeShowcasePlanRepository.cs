using ShareBook.Domain;
using ShareBook.Repository.Repository;
using System.Linq;

namespace ShareBook.Repository;

public class HomeShowcasePlanRepository(ApplicationDbContext context) : IHomeShowcasePlanRepository
{
    private readonly EntityCrud<HomeShowcasePlan> _crud = new EntityCrud<HomeShowcasePlan>(context);

    public IQueryable<HomeShowcasePlan> Get() => _crud.Get();
}
