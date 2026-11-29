using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Aprovacoes_E3 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Autoaprovacao",
                schema: "esteira",
                table: "EtapaFluxo",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ConfirmadaEm",
                schema: "esteira",
                table: "EtapaFluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DecididaEm",
                schema: "esteira",
                table: "EtapaFluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecididaPorNome",
                schema: "esteira",
                table: "EtapaFluxo",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DecididaPorSub",
                schema: "esteira",
                table: "EtapaFluxo",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MotivoDaDecisao",
                schema: "esteira",
                table: "EtapaFluxo",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Autoaprovacao",
                schema: "esteira",
                table: "EtapaFluxo");

            migrationBuilder.DropColumn(
                name: "ConfirmadaEm",
                schema: "esteira",
                table: "EtapaFluxo");

            migrationBuilder.DropColumn(
                name: "DecididaEm",
                schema: "esteira",
                table: "EtapaFluxo");

            migrationBuilder.DropColumn(
                name: "DecididaPorNome",
                schema: "esteira",
                table: "EtapaFluxo");

            migrationBuilder.DropColumn(
                name: "DecididaPorSub",
                schema: "esteira",
                table: "EtapaFluxo");

            migrationBuilder.DropColumn(
                name: "MotivoDaDecisao",
                schema: "esteira",
                table: "EtapaFluxo");
        }
    }
}
