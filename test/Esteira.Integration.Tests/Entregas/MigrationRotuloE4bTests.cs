using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Esteira.Integration.Tests.Entregas
{
    // E4b.1 (spec 07-versao-e-rotulo.md, "Dados"): migration expand-only, índice único filtrado ProjetoId+Versao.
    [Trait("Fatia", "E4b")]
    public class MigrationRotuloE4bTests(InfraestruturaFixture infra)
    {
        private static Migration Migracao()
            => (Migration)Activator.CreateInstance(
                typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Rotulo_E4b" && typeof(Migration).IsAssignableFrom(t)))!;

        [Fact, DisplayName("Expand-only: só colunas anuláveis/com padrão e um índice; nada de drop, rename nem not-null sem default")]
        public void ExpandOnly()
        {
            var operacoes = Migracao().UpOperations;

            operacoes.Should().OnlyContain(o => o is AddColumnOperation || o is CreateIndexOperation);
            operacoes.OfType<AddColumnOperation>().Should().OnlyContain(c => c.IsNullable || c.DefaultValue != null);
            operacoes.OfType<AddColumnOperation>().Select(c => $"{c.Table}.{c.Name}").Should().BeEquivalentTo(
                "Fluxo.RotuladoEm", "Fluxo.RotuloFalhouEm", "Fluxo.TentativasDeRotulo");
        }

        [Fact, DisplayName("Índice único filtrado Fluxo(ProjetoId, Versao) onde Versao não é nulo; colunas novas existem; tentativas padrão 0")]
        public async Task IndiceEColunas()
        {
            await using var conexao = new NpgsqlConnection(infra.ConnectionString);
            await conexao.OpenAsync(TestContext.Current.CancellationToken);

            async Task<List<string>> Consulta(string sql)
            {
                await using var cmd = new NpgsqlCommand(sql, conexao);
                var l = new List<string>();
                await using var r = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
                while (await r.ReadAsync(TestContext.Current.CancellationToken)) l.Add(r.GetString(0));
                return l;
            }

            var unicos = await Consulta("select indexdef from pg_indexes where schemaname = 'esteira' and tablename = 'Fluxo' and indexdef like 'CREATE UNIQUE%'");
            unicos.Should().Contain(d => d.Contains("(\"ProjetoId\", \"Versao\")") && d.Contains("WHERE (\"Versao\" IS NOT NULL)"));

            (await Consulta("select column_name from information_schema.columns where table_schema='esteira' and table_name='Fluxo' and column_name in ('RotuladoEm','RotuloFalhouEm','TentativasDeRotulo')"))
                .Should().HaveCount(3);
            (await Consulta("select column_default from information_schema.columns where table_schema='esteira' and table_name='Fluxo' and column_name='TentativasDeRotulo'"))
                .Should().Equal("0");
        }
    }
}
