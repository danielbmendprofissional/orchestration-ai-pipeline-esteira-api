using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class ContencaoEmProducao : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ContencaoEmProducao",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ProjetoGitLabId = table.Column<long>(type: "bigint", nullable: false),
                    MrIid = table.Column<long>(type: "bigint", nullable: false),
                    ShaEmProducao = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Contido = table.Column<bool>(type: "boolean", nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ContencaoEmProducao", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ContencaoEmProducao_PublicId",
                schema: "esteira",
                table: "ContencaoEmProducao",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ContencaoEmProducao_ShaEmProducao_ProjetoGitLabId_MrIid",
                schema: "esteira",
                table: "ContencaoEmProducao",
                columns: new[] { "ShaEmProducao", "ProjetoGitLabId", "MrIid" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ContencaoEmProducao",
                schema: "esteira");
        }
    }
}
