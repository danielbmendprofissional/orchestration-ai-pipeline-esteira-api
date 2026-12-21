using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class FatiaExcluida_E8 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FatiaExcluida",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AplicacaoId = table.Column<long>(type: "bigint", nullable: false),
                    CodigoFatia = table.Column<string>(type: "text", nullable: false),
                    SemFlag = table.Column<bool>(type: "boolean", nullable: false),
                    IssueDeLimpezaNumero = table.Column<long>(type: "bigint", nullable: true),
                    ExcluidaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExcluidaPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ExcluidaPorNome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    MotivoExclusao = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FatiaExcluida", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FatiaExcluida_Aplicacao_AplicacaoId",
                        column: x => x.AplicacaoId,
                        principalSchema: "esteira",
                        principalTable: "Aplicacao",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FatiaExcluida_AplicacaoId_CodigoFatia",
                schema: "esteira",
                table: "FatiaExcluida",
                columns: new[] { "AplicacaoId", "CodigoFatia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FatiaExcluida_PublicId",
                schema: "esteira",
                table: "FatiaExcluida",
                column: "PublicId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FatiaExcluida",
                schema: "esteira");
        }
    }
}
