using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ShareBook.Domain;

namespace ShareBook.Repository.Mapping;

public class OperationalEvidenceMap : IEntityTypeConfiguration<OperationalEvidence>
{
    public void Configure(EntityTypeBuilder<OperationalEvidence> entityBuilder)
    {
        entityBuilder.HasKey(evidence => evidence.Id);
        entityBuilder.Property(evidence => evidence.Kind).HasMaxLength(32).IsRequired();
        entityBuilder.Property(evidence => evidence.Source).HasMaxLength(160).IsRequired();
        entityBuilder.Property(evidence => evidence.Note).HasMaxLength(500);
        entityBuilder.HasIndex(evidence => new { evidence.Kind, evidence.OccurredAtUtc });
    }
}
