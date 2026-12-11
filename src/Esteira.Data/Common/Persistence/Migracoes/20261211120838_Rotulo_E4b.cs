using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Rotulo_E4b : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RotuladoEm",
                schema: "esteira",
                table: "Fluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RotuloFalhouEm",
                schema: "esteira",
                table: "Fluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TentativasDeRotulo",
                schema: "esteira",
                table: "Fluxo",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Fluxo_ProjetoId_Versao",
                schema: "esteira",
                table: "Fluxo",
                columns: new[] { "ProjetoId", "Versao" },
                unique: true,
                filter: "\"Versao\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Fluxo_ProjetoId_Versao",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "RotuladoEm",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "RotuloFalhouEm",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "TentativasDeRotulo",
                schema: "esteira",
                table: "Fluxo");
        }
    }
}
