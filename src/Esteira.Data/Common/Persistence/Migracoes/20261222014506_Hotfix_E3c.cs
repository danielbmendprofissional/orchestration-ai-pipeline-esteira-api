using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Hotfix_E3c : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "PedidoDeHotfixId",
                schema: "esteira",
                table: "Entrega",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SuperadaEm",
                schema: "esteira",
                table: "Entrega",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Tipo",
                schema: "esteira",
                table: "Entrega",
                type: "text",
                nullable: false,
                defaultValue: "normal");

            migrationBuilder.AddColumn<long>(
                name: "PedidoDeHotfixId",
                schema: "esteira",
                table: "AcaoBot",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PedidoDeHotfix",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    AplicacaoId = table.Column<long>(type: "bigint", nullable: false),
                    ProjetoId = table.Column<long>(type: "bigint", nullable: false),
                    IssueNumero = table.Column<long>(type: "bigint", nullable: false),
                    Motivo = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Executor = table.Column<string>(type: "text", nullable: false),
                    PedidoPorPessoaId = table.Column<long>(type: "bigint", nullable: false),
                    PedidoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PedidoDeHotfix", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PedidoDeHotfix_Aplicacao_AplicacaoId",
                        column: x => x.AplicacaoId,
                        principalSchema: "esteira",
                        principalTable: "Aplicacao",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PedidoDeHotfix_Pessoa_PedidoPorPessoaId",
                        column: x => x.PedidoPorPessoaId,
                        principalSchema: "esteira",
                        principalTable: "Pessoa",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PedidoDeHotfix_Projeto_ProjetoId",
                        column: x => x.ProjetoId,
                        principalSchema: "esteira",
                        principalTable: "Projeto",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Entrega_PedidoDeHotfixId",
                schema: "esteira",
                table: "Entrega",
                column: "PedidoDeHotfixId",
                unique: true,
                filter: "\"PedidoDeHotfixId\" IS NOT NULL AND \"Situacao\" <> 'cancelada' AND \"SuperadaEm\" IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Entrega_HotfixComPedido",
                schema: "esteira",
                table: "Entrega",
                sql: "(\"Tipo\" = 'hotfix') = (\"PedidoDeHotfixId\" IS NOT NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_AcaoBot_PedidoDeHotfixId",
                schema: "esteira",
                table: "AcaoBot",
                column: "PedidoDeHotfixId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AcaoBot_FatiaOuPedido",
                schema: "esteira",
                table: "AcaoBot",
                sql: "\"PedidoDeHotfixId\" IS NULL OR \"FatiaCodigo\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PedidoDeHotfix_AplicacaoId_IssueNumero",
                schema: "esteira",
                table: "PedidoDeHotfix",
                columns: new[] { "AplicacaoId", "IssueNumero" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PedidoDeHotfix_PedidoPorPessoaId",
                schema: "esteira",
                table: "PedidoDeHotfix",
                column: "PedidoPorPessoaId");

            migrationBuilder.CreateIndex(
                name: "IX_PedidoDeHotfix_ProjetoId",
                schema: "esteira",
                table: "PedidoDeHotfix",
                column: "ProjetoId");

            migrationBuilder.CreateIndex(
                name: "IX_PedidoDeHotfix_PublicId",
                schema: "esteira",
                table: "PedidoDeHotfix",
                column: "PublicId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AcaoBot_PedidoDeHotfix_PedidoDeHotfixId",
                schema: "esteira",
                table: "AcaoBot",
                column: "PedidoDeHotfixId",
                principalSchema: "esteira",
                principalTable: "PedidoDeHotfix",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Entrega_PedidoDeHotfix_PedidoDeHotfixId",
                schema: "esteira",
                table: "Entrega",
                column: "PedidoDeHotfixId",
                principalSchema: "esteira",
                principalTable: "PedidoDeHotfix",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AcaoBot_PedidoDeHotfix_PedidoDeHotfixId",
                schema: "esteira",
                table: "AcaoBot");

            migrationBuilder.DropForeignKey(
                name: "FK_Entrega_PedidoDeHotfix_PedidoDeHotfixId",
                schema: "esteira",
                table: "Entrega");

            migrationBuilder.DropTable(
                name: "PedidoDeHotfix",
                schema: "esteira");

            migrationBuilder.DropIndex(
                name: "IX_Entrega_PedidoDeHotfixId",
                schema: "esteira",
                table: "Entrega");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Entrega_HotfixComPedido",
                schema: "esteira",
                table: "Entrega");

            migrationBuilder.DropIndex(
                name: "IX_AcaoBot_PedidoDeHotfixId",
                schema: "esteira",
                table: "AcaoBot");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AcaoBot_FatiaOuPedido",
                schema: "esteira",
                table: "AcaoBot");

            migrationBuilder.DropColumn(
                name: "PedidoDeHotfixId",
                schema: "esteira",
                table: "Entrega");

            migrationBuilder.DropColumn(
                name: "SuperadaEm",
                schema: "esteira",
                table: "Entrega");

            migrationBuilder.DropColumn(
                name: "Tipo",
                schema: "esteira",
                table: "Entrega");

            migrationBuilder.DropColumn(
                name: "PedidoDeHotfixId",
                schema: "esteira",
                table: "AcaoBot");
        }
    }
}
