using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Liberacao_E7 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "TravadaEm",
                schema: "esteira",
                table: "NotaDeEntrega",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LiberacaoDecididaEm",
                schema: "esteira",
                table: "Entrega",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LiberacaoDecididaPorSub",
                schema: "esteira",
                table: "Entrega",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "DivergenciaDeFlag",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ProjetoId = table.Column<long>(type: "bigint", nullable: false),
                    Ambiente = table.Column<string>(type: "text", nullable: false),
                    CodigoFatia = table.Column<string>(type: "text", nullable: false),
                    Esperado = table.Column<string>(type: "text", nullable: false),
                    Real = table.Column<string>(type: "text", nullable: false),
                    DetectadaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResolvidaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DivergenciaDeFlag", x => x.Id);
                    table.CheckConstraint("CK_DivergenciaDeFlag_SoProducao", "\"Ambiente\" = 'producao'");
                    table.ForeignKey(
                        name: "FK_DivergenciaDeFlag_Projeto_ProjetoId",
                        column: x => x.ProjetoId,
                        principalSchema: "esteira",
                        principalTable: "Projeto",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "FlagDoAmbiente",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ProjetoId = table.Column<long>(type: "bigint", nullable: false),
                    Ambiente = table.Column<string>(type: "text", nullable: false),
                    CodigoFatia = table.Column<string>(type: "text", nullable: false),
                    Ligado = table.Column<bool>(type: "boolean", nullable: false),
                    Estado = table.Column<string>(type: "text", nullable: false),
                    AtualizadoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    AtualizadoPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FlagDoAmbiente", x => x.Id);
                    table.CheckConstraint("CK_FlagDoAmbiente_SoProducao", "\"Ambiente\" = 'producao'");
                    table.ForeignKey(
                        name: "FK_FlagDoAmbiente_Projeto_ProjetoId",
                        column: x => x.ProjetoId,
                        principalSchema: "esteira",
                        principalTable: "Projeto",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "LiberacaoDaFatia",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AplicacaoId = table.Column<long>(type: "bigint", nullable: false),
                    CodigoFatia = table.Column<string>(type: "text", nullable: false),
                    EntregaId = table.Column<long>(type: "bigint", nullable: false),
                    Estado = table.Column<string>(type: "text", nullable: false),
                    SemFlag = table.Column<bool>(type: "boolean", nullable: false),
                    DecididaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecididaPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    DecididaPorNome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Autoaprovacao = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    MotivoAutoaprovacao = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    LiberadaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LiberacaoDaFatia", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LiberacaoDaFatia_Aplicacao_AplicacaoId",
                        column: x => x.AplicacaoId,
                        principalSchema: "esteira",
                        principalTable: "Aplicacao",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_LiberacaoDaFatia_Entrega_EntregaId",
                        column: x => x.EntregaId,
                        principalSchema: "esteira",
                        principalTable: "Entrega",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DivergenciaDeFlag_ProjetoId_Ambiente_CodigoFatia",
                schema: "esteira",
                table: "DivergenciaDeFlag",
                columns: new[] { "ProjetoId", "Ambiente", "CodigoFatia" },
                unique: true,
                filter: "\"ResolvidaEm\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_DivergenciaDeFlag_PublicId",
                schema: "esteira",
                table: "DivergenciaDeFlag",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FlagDoAmbiente_ProjetoId_Ambiente_CodigoFatia",
                schema: "esteira",
                table: "FlagDoAmbiente",
                columns: new[] { "ProjetoId", "Ambiente", "CodigoFatia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FlagDoAmbiente_PublicId",
                schema: "esteira",
                table: "FlagDoAmbiente",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LiberacaoDaFatia_AplicacaoId_CodigoFatia",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                columns: new[] { "AplicacaoId", "CodigoFatia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LiberacaoDaFatia_EntregaId",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                column: "EntregaId");

            migrationBuilder.CreateIndex(
                name: "IX_LiberacaoDaFatia_PublicId",
                schema: "esteira",
                table: "LiberacaoDaFatia",
                column: "PublicId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DivergenciaDeFlag",
                schema: "esteira");

            migrationBuilder.DropTable(
                name: "FlagDoAmbiente",
                schema: "esteira");

            migrationBuilder.DropTable(
                name: "LiberacaoDaFatia",
                schema: "esteira");

            migrationBuilder.DropColumn(
                name: "TravadaEm",
                schema: "esteira",
                table: "NotaDeEntrega");

            migrationBuilder.DropColumn(
                name: "LiberacaoDecididaEm",
                schema: "esteira",
                table: "Entrega");

            migrationBuilder.DropColumn(
                name: "LiberacaoDecididaPorSub",
                schema: "esteira",
                table: "Entrega");
        }
    }
}
