using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ShareBook.Domain;

namespace ShareBook.Repository.Mapping;

public class DependencyHealthSampleMap : IEntityTypeConfiguration<DependencyHealthSample>
{
    public void Configure(EntityTypeBuilder<DependencyHealthSample> entityBuilder)
    {
        entityBuilder.HasKey(sample => sample.Id);
        entityBuilder.Property(sample => sample.Dependency).HasMaxLength(64).IsRequired();
        entityBuilder.Property(sample => sample.State).HasMaxLength(32).IsRequired();
        entityBuilder.Property(sample => sample.Source).HasMaxLength(120).IsRequired();
        entityBuilder.Property(sample => sample.FailureCode).HasMaxLength(120);
        entityBuilder.Property(sample => sample.DetailsJson).HasColumnType("jsonb").IsRequired();
        entityBuilder.HasIndex(sample => new { sample.Dependency, sample.ObservedAtUtc });
    }
}
