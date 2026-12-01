using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Orquestracao_E4 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "SuperadoEm",
                schema: "esteira",
                table: "Fluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "SuperadoPorFluxoId",
                schema: "esteira",
                table: "Fluxo",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TentativasDeDisparo",
                schema: "esteira",
                table: "EtapaFluxo",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AlterColumn<string>(
                name: "FatiaCodigo",
                schema: "esteira",
                table: "AcaoBot",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<string>(
                name: "Ambiente",
                schema: "esteira",
                table: "AcaoBot",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "FluxoId",
                schema: "esteira",
                table: "AcaoBot",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Deploy",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    EtapaFluxoId = table.Column<long>(type: "bigint", nullable: false),
                    Destino = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Ordem = table.Column<int>(type: "integer", nullable: false),
                    Estado = table.Column<string>(type: "text", nullable: false),
                    PipelineGitLabId = table.Column<long>(type: "bigint", nullable: true),
                    AtualizadoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Deploy", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Deploy_EtapaFluxo_EtapaFluxoId",
                        column: x => x.EtapaFluxoId,
                        principalSchema: "esteira",
                        principalTable: "EtapaFluxo",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "FilaAmbiente",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ProjetoId = table.Column<long>(type: "bigint", nullable: false),
                    Ambiente = table.Column<string>(type: "text", nullable: false),
                    FluxoId = table.Column<long>(type: "bigint", nullable: false),
                    EntrouEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FilaAmbiente", x => x.Id);
                    table.CheckConstraint("CK_FilaAmbiente_SoHmlEProducao", "\"Ambiente\" IN ('hml', 'producao')");
                    table.ForeignKey(
                        name: "FK_FilaAmbiente_Fluxo_FluxoId",
                        column: x => x.FluxoId,
                        principalSchema: "esteira",
                        principalTable: "Fluxo",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_FilaAmbiente_Projeto_ProjetoId",
                        column: x => x.ProjetoId,
                        principalSchema: "esteira",
                        principalTable: "Projeto",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AcaoBot_FluxoId",
                schema: "esteira",
                table: "AcaoBot",
                column: "FluxoId");

            migrationBuilder.CreateIndex(
                name: "IX_Deploy_EtapaFluxoId_Destino",
                schema: "esteira",
                table: "Deploy",
                columns: new[] { "EtapaFluxoId", "Destino" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Deploy_PublicId",
                schema: "esteira",
                table: "Deploy",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FilaAmbiente_FluxoId_Ambiente",
                schema: "esteira",
                table: "FilaAmbiente",
                columns: new[] { "FluxoId", "Ambiente" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FilaAmbiente_ProjetoId_Ambiente_EntrouEm_Id",
                schema: "esteira",
                table: "FilaAmbiente",
                columns: new[] { "ProjetoId", "Ambiente", "EntrouEm", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_FilaAmbiente_PublicId",
                schema: "esteira",
                table: "FilaAmbiente",
                column: "PublicId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AcaoBot_Fluxo_FluxoId",
                schema: "esteira",
                table: "AcaoBot",
                column: "FluxoId",
                principalSchema: "esteira",
                principalTable: "Fluxo",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AcaoBot_Fluxo_FluxoId",
                schema: "esteira",
                table: "AcaoBot");

            migrationBuilder.DropTable(
                name: "Deploy",
                schema: "esteira");

            migrationBuilder.DropTable(
                name: "FilaAmbiente",
                schema: "esteira");

            migrationBuilder.DropIndex(
                name: "IX_AcaoBot_FluxoId",
                schema: "esteira",
                table: "AcaoBot");

            migrationBuilder.DropColumn(
                name: "SuperadoEm",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "SuperadoPorFluxoId",
                schema: "esteira",
                table: "Fluxo");

            migrationBuilder.DropColumn(
                name: "TentativasDeDisparo",
                schema: "esteira",
                table: "EtapaFluxo");

            migrationBuilder.DropColumn(
                name: "Ambiente",
                schema: "esteira",
                table: "AcaoBot");

            migrationBuilder.DropColumn(
                name: "FluxoId",
                schema: "esteira",
                table: "AcaoBot");

            migrationBuilder.AlterColumn<string>(
                name: "FatiaCodigo",
                schema: "esteira",
                table: "AcaoBot",
                type: "text",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }
    }
}
