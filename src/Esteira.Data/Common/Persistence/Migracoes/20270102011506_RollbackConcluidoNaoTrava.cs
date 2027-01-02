using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class RollbackConcluidoNaoTrava : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RollbackDoProjeto_ProjetoId",
                schema: "esteira",
                table: "RollbackDoProjeto");

            migrationBuilder.CreateIndex(
                name: "IX_RollbackDoProjeto_ProjetoId",
                schema: "esteira",
                table: "RollbackDoProjeto",
                column: "ProjetoId",
                unique: true,
                filter: "\"EncerradoEm\" IS NULL AND \"Estado\" <> 'concluido'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_RollbackDoProjeto_ProjetoId",
                schema: "esteira",
                table: "RollbackDoProjeto");

            migrationBuilder.CreateIndex(
                name: "IX_RollbackDoProjeto_ProjetoId",
                schema: "esteira",
                table: "RollbackDoProjeto",
                column: "ProjetoId",
                unique: true,
                filter: "\"EncerradoEm\" IS NULL");
        }
    }
}
