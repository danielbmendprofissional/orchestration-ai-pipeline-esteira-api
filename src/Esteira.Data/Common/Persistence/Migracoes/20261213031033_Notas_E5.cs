using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Esteira.Data.Common.Persistence.Migracoes
{
    /// <inheritdoc />
    public partial class Notas_E5 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "NotasGeradasEm",
                schema: "esteira",
                table: "Fluxo",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "InsumoDasNotas",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FluxoId = table.Column<long>(type: "bigint", nullable: false),
                    Endpoints = table.Column<string>(type: "jsonb", nullable: false),
                    Rotas = table.Column<string>(type: "jsonb", nullable: false),
                    Screenshots = table.Column<string>(type: "jsonb", nullable: false),
                    RecebidoEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InsumoDasNotas", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InsumoDasNotas_Fluxo_FluxoId",
                        column: x => x.FluxoId,
                        principalSchema: "esteira",
                        principalTable: "Fluxo",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "NotaDeEntrega",
                schema: "esteira",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    FluxoId = table.Column<long>(type: "bigint", nullable: false),
                    CodigoFatia = table.Column<string>(type: "text", nullable: false),
                    Titulo = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Texto = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    Origem = table.Column<string>(type: "text", nullable: false),
                    GeradaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EditadaEm = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EditadaPorSub = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    EditadaPorNome = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Versao = table.Column<int>(type: "integer", nullable: false),
                    PublicId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NotaDeEntrega", x => x.Id);
                    table.ForeignKey(
                        name: "FK_NotaDeEntrega_Fluxo_FluxoId",
                        column: x => x.FluxoId,
                        principalSchema: "esteira",
                        principalTable: "Fluxo",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InsumoDasNotas_FluxoId",
                schema: "esteira",
                table: "InsumoDasNotas",
                column: "FluxoId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_InsumoDasNotas_PublicId",
                schema: "esteira",
                table: "InsumoDasNotas",
                column: "PublicId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NotaDeEntrega_FluxoId_CodigoFatia",
                schema: "esteira",
                table: "NotaDeEntrega",
                columns: new[] { "FluxoId", "CodigoFatia" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_NotaDeEntrega_PublicId",
                schema: "esteira",
                table: "NotaDeEntrega",
                column: "PublicId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InsumoDasNotas",
                schema: "esteira");

            migrationBuilder.DropTable(
                name: "NotaDeEntrega",
                schema: "esteira");

            migrationBuilder.DropColumn(
                name: "NotasGeradasEm",
                schema: "esteira",
                table: "Fluxo");
        }
    }
}
