using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Excecoes_E2b : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Excecao",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AplicacaoId = table.Column<long>(type: "bigint", nullable: false),
                    ChaveDoTipo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    AchadoTitulo = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    AchadoFonte = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    AchadoRegraId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    AchadoSeveridade = table.Column<string>(type: "text", nullable: false),
                    Tipo = table.Column<string>(type: "text", nullable: false),
                    ValidaAte = table.Column<DateOnly>(type: "date", nullable: false),
                    Motivo = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Estado = table.Column<string>(type: "text", nullable: false),
                    Origem = table.Column<string>(type: "text", nullable: false),
                    PedidaPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PedidaPorNome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    PedidaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DecididaPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    DecididaPorNome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    DecididaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    MotivoDaDecisao = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Autoaprovacao = table.Column<bool>(type: "boolean", nullable: false),
                    OrdenadaPor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    RenovaId = table.Column<long>(type: "bigint", nullable: true),
                    EntregaId = table.Column<long>(type: "bigint", nullable: true),
                    FluxoId = table.Column<long>(type: "bigint", nullable: true),
                    Ambientes = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Excecao", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Excecao_Aplicacao_AplicacaoId",
                        column: x => x.AplicacaoId,
                        principalSchema: "esteira",
                        principalTable: "Aplicacao",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Excecao_Excecao_RenovaId",
                        column: x => x.RenovaId,
                        principalSchema: "esteira",
                        principalTable: "Excecao",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Excecao_AplicacaoId_ChaveDoTipo",
                schema: "esteira",
                table: "Excecao",
                columns: new[] { "AplicacaoId", "ChaveDoTipo" },
                unique: true,
                filter: "\"Estado\" = 'pendente'");

            migrationBuilder.CreateIndex(
                name: "IX_Excecao_AplicacaoId_Estado",
                schema: "esteira",
                table: "Excecao",
                columns: new[] { "AplicacaoId", "Estado" });

            migrationBuilder.CreateIndex(
                name: "IX_Excecao_PublicId",
                schema: "esteira",
                table: "Excecao",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Excecao_RenovaId",
                schema: "esteira",
                table: "Excecao",
                column: "RenovaId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Excecao",
                schema: "esteira");
        }
    }
}
