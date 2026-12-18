using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Cancelamento_E6 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ComContract",
                schema: "esteira",
                table: "FluxoFatia",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "CanceladoEm",
                schema: "esteira",
                table: "Fluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CanceladoPorNome",
                schema: "esteira",
                table: "Fluxo",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CanceladoPorSub",
                schema: "esteira",
                table: "Fluxo",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DestinoDoCodigo",
                schema: "esteira",
                table: "Fluxo",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "DesvinculadaDeEntregaId",
                schema: "esteira",
                table: "Fluxo",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "MotivoCancelamento",
                schema: "esteira",
                table: "Fluxo",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RevertidoEm",
                schema: "esteira",
                table: "Fluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "RevertidoPorRollbackId",
                schema: "esteira",
                table: "Fluxo",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShaAlvo",
                schema: "esteira",
                table: "AcaoBot",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "CancelamentoDeFatia",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AplicacaoId = table.Column<long>(type: "bigint", nullable: false),
                    CodigoFatia = table.Column<string>(type: "text", nullable: false),
                    FluxoId = table.Column<long>(type: "bigint", nullable: false),
                    Destino = table.Column<string>(type: "text", nullable: false),
                    Motivo = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    CanceladoPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CanceladoPorNome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CanceladoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CancelamentoDeFatia", x => x.Id);
                    table.CheckConstraint("CK_CancelamentoDeFatia_Destino", "\"Destino\" IN ('reverter', 'absorver')");
                    table.ForeignKey(
                        name: "FK_CancelamentoDeFatia_Aplicacao_AplicacaoId",
                        column: x => x.AplicacaoId,
                        principalSchema: "esteira",
                        principalTable: "Aplicacao",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CancelamentoDeFatia_Fluxo_FluxoId",
                        column: x => x.FluxoId,
                        principalSchema: "esteira",
                        principalTable: "Fluxo",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RollbackDoProjeto",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ProjetoId = table.Column<long>(type: "bigint", nullable: false),
                    EntregaId = table.Column<long>(type: "bigint", nullable: false),
                    FluxoRevertidoId = table.Column<long>(type: "bigint", nullable: false),
                    FluxoAlvoId = table.Column<long>(type: "bigint", nullable: false),
                    ShaAlvo = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Motivo = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    PedidoPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PedidoPorNome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PedidoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Estado = table.Column<string>(type: "text", nullable: false),
                    ContractIgnorado = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    MotivoContract = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ConcluidoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EncerradoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EncerradoPorFluxoId = table.Column<long>(type: "bigint", nullable: true),
                    Tentativa = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    ProximoDaCadeiaId = table.Column<long>(type: "bigint", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RollbackDoProjeto", x => x.Id);
                    table.CheckConstraint("CK_RollbackDoProjeto_ShaHex", "\"ShaAlvo\" ~ '^[0-9a-f]{40}$'");
                    table.ForeignKey(
                        name: "FK_RollbackDoProjeto_Entrega_EntregaId",
                        column: x => x.EntregaId,
                        principalSchema: "esteira",
                        principalTable: "Entrega",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RollbackDoProjeto_Projeto_ProjetoId",
                        column: x => x.ProjetoId,
                        principalSchema: "esteira",
                        principalTable: "Projeto",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Fluxo_CancelamentoCompleto",
                schema: "esteira",
                table: "Fluxo",
                sql: "(\"CanceladoEm\" IS NULL AND \"CanceladoPorSub\" IS NULL AND \"CanceladoPorNome\" IS NULL AND \"MotivoCancelamento\" IS NULL AND \"DestinoDoCodigo\" IS NULL) OR (\"CanceladoEm\" IS NOT NULL AND \"CanceladoPorSub\" IS NOT NULL AND \"CanceladoPorNome\" IS NOT NULL AND \"MotivoCancelamento\" IS NOT NULL AND \"DestinoDoCodigo\" IN ('reverter', 'absorver'))");

            migrationBuilder.CreateIndex(
                name: "IX_CancelamentoDeFatia_AplicacaoId_CodigoFatia",
                schema: "esteira",
                table: "CancelamentoDeFatia",
                columns: new[] { "AplicacaoId", "CodigoFatia" });

            migrationBuilder.CreateIndex(
                name: "IX_CancelamentoDeFatia_FluxoId_CodigoFatia",
                schema: "esteira",
                table: "CancelamentoDeFatia",
                columns: new[] { "FluxoId", "CodigoFatia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CancelamentoDeFatia_PublicId",
                schema: "esteira",
                table: "CancelamentoDeFatia",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RollbackDoProjeto_EntregaId",
                schema: "esteira",
                table: "RollbackDoProjeto",
                column: "EntregaId");

            migrationBuilder.CreateIndex(
                name: "IX_RollbackDoProjeto_ProjetoId",
                schema: "esteira",
                table: "RollbackDoProjeto",
                column: "ProjetoId",
                unique: true,
                filter: "\"EncerradoEm\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_RollbackDoProjeto_PublicId",
                schema: "esteira",
                table: "RollbackDoProjeto",
                column: "PublicId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CancelamentoDeFatia",
                schema: "esteira");

            migrationBuilder.DropTable(
                name: "RollbackDoProjeto",
                schema: "esteira");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Fluxo_CancelamentoCompleto",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "ComContract",
                schema: "esteira",
                table: "FluxoFatia");

            migrationBuilder.DropColumn(
                name: "CanceladoEm",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "CanceladoPorNome",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "CanceladoPorSub",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "DestinoDoCodigo",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "DesvinculadaDeEntregaId",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "MotivoCancelamento",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "RevertidoEm",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "RevertidoPorRollbackId",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "ShaAlvo",
                schema: "esteira",
                table: "AcaoBot");
        }
    }
}
