using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class AguardandoLiberacao_E7b : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Estado é texto sem check no banco: 'excluida' já cabe; o enum e o conversor passam a aceitá-lo.
            migrationBuilder.AddColumn<DateTime>(
                name: "CriadaEm",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.AddColumn<bool>(
                name: "LiberadaDepois",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExcluidaEm",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExcluidaPorSub",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExcluidaPorNome",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MotivoExclusao",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            // Linhas existentes: CriadaEm = data da decisão, se houver; senão a abertura da Entrega de origem (nunca o now() da migration).
            migrationBuilder.Sql(
                "UPDATE esteira.\"LiberacaoDaFatia\" l SET \"CriadaEm\" = COALESCE(l.\"DecididaEm\", " +
                "(SELECT e.\"AbertaEm\" FROM esteira.\"Entrega\" e WHERE e.\"Id\" = l.\"EntregaId\"), now());");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var coluna in new[] { "CriadaEm", "LiberadaDepois", "ExcluidaEm", "ExcluidaPorSub", "ExcluidaPorNome", "MotivoExclusao" })
                migrationBuilder.DropColumn(name: coluna, schema: "esteira", table: "LiberacaoDaFatia");
        }
    }
}
