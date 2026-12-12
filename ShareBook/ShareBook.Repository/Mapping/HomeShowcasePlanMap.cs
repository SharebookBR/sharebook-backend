using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ShareBook.Domain;

namespace ShareBook.Repository.Mapping;

public class HomeShowcasePlanMap : IEntityTypeConfiguration<HomeShowcasePlan>
{
    public void Configure(EntityTypeBuilder<HomeShowcasePlan> entityBuilder)
    {
        entityBuilder.HasKey(plan => plan.Id);

        entityBuilder.Property(plan => plan.WeekStart)
            .HasColumnType("date")
            .IsRequired();

        entityBuilder.HasIndex(plan => plan.WeekStart)
            .IsUnique();

        entityBuilder.HasOne(plan => plan.Category)
            .WithMany()
            .HasForeignKey(plan => plan.CategoryId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
