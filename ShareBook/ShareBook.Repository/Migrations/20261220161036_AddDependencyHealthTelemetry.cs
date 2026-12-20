using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShareBook.Infra.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDependencyHealthTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DependencyHealthSamples",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Dependency = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    State = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ObservedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LatencyMilliseconds = table.Column<double>(type: "double precision", nullable: true),
                    Source = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    DetailsJson = table.Column<string>(type: "jsonb", nullable: false),
                    FailureCode = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DependencyHealthSamples", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OperationalEvidences",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    OccurredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Source = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperationalEvidences", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DependencyHealthSamples_Dependency_ObservedAtUtc",
                table: "DependencyHealthSamples",
                columns: new[] { "Dependency", "ObservedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_OperationalEvidences_Kind_OccurredAtUtc",
                table: "OperationalEvidences",
                columns: new[] { "Kind", "OccurredAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DependencyHealthSamples");

            migrationBuilder.DropTable(
                name: "OperationalEvidences");
        }
    }
}
