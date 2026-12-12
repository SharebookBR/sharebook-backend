using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ShareBook.Infra.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddHomeShowcasePlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "HomeShowcasePlans",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    WeekStart = table.Column<DateOnly>(type: "date", nullable: false),
                    CategoryId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreationDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HomeShowcasePlans", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HomeShowcasePlans_Categories_CategoryId",
                        column: x => x.CategoryId,
                        principalTable: "Categories",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_HomeShowcasePlans_CategoryId",
                table: "HomeShowcasePlans",
                column: "CategoryId");

            migrationBuilder.CreateIndex(
                name: "IX_HomeShowcasePlans_WeekStart",
                table: "HomeShowcasePlans",
                column: "WeekStart",
                unique: true);

            migrationBuilder.Sql("""
                INSERT INTO "HomeShowcasePlans" ("Id", "WeekStart", "CategoryId", "CreationDate")
                SELECT planned."Id", planned."WeekStart", category."Id", NOW()
                FROM (VALUES
                    ('38aa0b56-91c1-4879-b2c7-d2e01981b73e'::uuid, DATE '2026-12-07', 'Dados', 'Tecnologia'),
                    ('5e4aac76-ef3f-448f-b3e0-1ee4d45b8138'::uuid, DATE '2026-12-14', 'Valores e Emoções', 'Infantil/Juvenil'),
                    ('60188f3a-6429-4491-b5c2-35a3b10485e1'::uuid, DATE '2026-12-21', 'Terror', 'Ficção'),
                    ('3fefc963-5e2a-4445-b737-d7c4a20af8e3'::uuid, DATE '2026-12-28', 'Poesia Lírica', 'Poesia & Artes'),
                    ('4012ab62-a405-40aa-b957-1c47b40848d4'::uuid, DATE '2027-01-04', 'IA', 'Tecnologia'),
                    ('3ae54937-c077-467c-a350-365cc7b48601'::uuid, DATE '2027-01-11', 'Clássicos Infantis', 'Infantil/Juvenil'),
                    ('d2a88d39-e026-4380-9a8f-b262d373c592'::uuid, DATE '2027-01-18', 'Fantasia', 'Ficção'),
                    ('a19486bd-53dc-40e4-83b8-51c02d5efeb6'::uuid, DATE '2027-01-25', 'HQs e Mangás', 'Infantil/Juvenil'),
                    ('2c3050b7-3135-411d-b94b-f0792f227984'::uuid, DATE '2027-02-01', 'Drama Social', 'Drama'),
                    ('f6892ece-d3a2-4d66-aa28-871c0de302ed'::uuid, DATE '2027-02-08', 'Animais e Natureza', 'Infantil/Juvenil'),
                    ('c061edbb-8c49-4020-9b05-856db267c432'::uuid, DATE '2027-02-15', 'Cloud', 'Tecnologia'),
                    ('8ebb7d9c-e16c-4aba-a59c-7313e793a0a7'::uuid, DATE '2027-02-22', 'Cultura Brasileira / Folclore', 'Infantil/Juvenil'),
                    ('481b2134-594c-4c60-9cb8-099328496111'::uuid, DATE '2027-03-01', 'Aventura', 'Ficção'),
                    ('4640b6e6-9ccd-4b6b-bfaa-83ccedec24d2'::uuid, DATE '2027-03-08', 'Aventuras e Fantasia', 'Infantil/Juvenil'),
                    ('58b57969-d16e-49e7-b316-f0069b8a0670'::uuid, DATE '2027-03-15', 'Matemática Discreta e Grafos', 'Matemática & Lógica'),
                    ('cf23d76d-91c0-45ae-8949-b6a2d88a32f5'::uuid, DATE '2027-03-22', 'Poesia Infantil', 'Infantil/Juvenil'),
                    ('39c58bb9-2550-4255-884b-ffe71b2bcd26'::uuid, DATE '2027-03-29', 'DevOps', 'Tecnologia'),
                    ('ef36a81b-631c-4e26-889b-731368bdba43'::uuid, DATE '2027-04-05', 'Bebês e Crianças Pequenas', 'Infantil/Juvenil'),
                    ('5cc973b5-c532-4a9a-9184-3504b456673a'::uuid, DATE '2027-04-12', 'Drama Moral / Ético', 'Drama'),
                    ('9ce80b46-6116-4d19-a806-e25118afd13d'::uuid, DATE '2027-04-19', 'Diversão e Humor', 'Infantil/Juvenil'),
                    ('bc6408d4-5682-42ad-a93d-04caefc22fc6'::uuid, DATE '2027-04-26', 'Backend', 'Tecnologia'),
                    ('624c8742-3d88-4eb1-b90f-f39e10c19b5d'::uuid, DATE '2027-05-03', 'Educativos / Aprendizado', 'Infantil/Juvenil'),
                    ('ae2804c8-5a5c-422f-ae29-4689f709120b'::uuid, DATE '2027-05-10', 'Drama Satírico / Irônico', 'Drama'),
                    ('68c641d0-7611-45a0-969d-c1854034c07f'::uuid, DATE '2027-05-17', 'Inclusão e Diversidade', 'Infantil/Juvenil'),
                    ('1c4bb023-8d8e-4cf7-b8e3-da47c4ac23d0'::uuid, DATE '2027-05-24', 'Frontend', 'Tecnologia')
                ) AS planned("Id", "WeekStart", "CategoryName", "ParentName")
                JOIN "Categories" category ON category."Name" = planned."CategoryName"
                JOIN "Categories" parent ON parent."Id" = category."ParentCategoryId"
                    AND parent."Name" = planned."ParentName";
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HomeShowcasePlans");
        }
    }
}
