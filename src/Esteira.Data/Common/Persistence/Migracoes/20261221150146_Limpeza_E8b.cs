using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Limpeza_E8b : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "IssueDeLimpezaNumero",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "PrazoLimpezaDias",
                schema: "esteira",
                table: "Aplicacao",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Aplicacao_PrazoLimpezaDiasFaixa",
                schema: "esteira",
                table: "Aplicacao",
                sql: "\"PrazoLimpezaDias\" >= 7 AND \"PrazoLimpezaDias\" <= 365");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Aplicacao_PrazoLimpezaDiasFaixa",
                schema: "esteira",
                table: "Aplicacao");

            migrationBuilder.DropColumn(
                name: "IssueDeLimpezaNumero",
                schema: "esteira",
                table: "LiberacaoDaFatia");

            migrationBuilder.DropColumn(
                name: "PrazoLimpezaDias",
                schema: "esteira",
                table: "Aplicacao");
        }
    }
}
