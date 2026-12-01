using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Esteira.Integration.Tests.Entregas
{
    // E4.1 (spec 06-orquestracao-do-fluxo.md, "Dados"): migration expand-only.
    [Trait("Fatia", "E4")]
    public class MigrationOrquestracaoE4Tests(InfraestruturaFixture infra)
    {
        private static Migration Migracao()
            => (Migration)Activator.CreateInstance(
                typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Orquestracao_E4" && typeof(Migration).IsAssignableFrom(t)))!;

        [Fact, DisplayName("Expand-only: só cria tabelas, colunas e índices; nada de drop, rename nem not-null sem default")]
        public void ExpandOnly()
        {
            var operacoes = Migracao().UpOperations;

            operacoes.OfType<CreateTableOperation>().Select(o => o.Name).Should().BeEquivalentTo("FilaAmbiente", "Deploy");
            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation || o is AddColumnOperation || o is AddForeignKeyOperation || o is AlterColumnOperation);
            operacoes.OfType<AddColumnOperation>().Should().OnlyContain(c => c.IsNullable || c.DefaultValue != null);
            operacoes.OfType<AddColumnOperation>().Select(c => $"{c.Table}.{c.Name}").Should().BeEquivalentTo(
                "Fluxo.SuperadoEm", "Fluxo.SuperadoPorFluxoId", "EtapaFluxo.TentativasDeDisparo", "AcaoBot.FluxoId", "AcaoBot.Ambiente");

            var alter = operacoes.OfType<AlterColumnOperation>().Should().ContainSingle().Subject;
            (alter.Table, alter.Name, alter.IsNullable).Should().Be(("AcaoBot", "FatiaCodigo", true));
        }

        [Fact, DisplayName("Índices únicos: fila por FluxoId+Ambiente e Deploy por EtapaFluxoId+Destino; colunas novas existem")]
        public async Task IndicesEColunas()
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

            var unicos = await Consulta("select indexdef from pg_indexes where schemaname = 'esteira' and indexdef like 'CREATE UNIQUE%' and tablename in ('FilaAmbiente','Deploy')");
            unicos.Should().Contain(d => d.Contains("(\"FluxoId\", \"Ambiente\")"));
            unicos.Should().Contain(d => d.Contains("(\"EtapaFluxoId\", \"Destino\")"));

            (await Consulta("select column_name from information_schema.columns where table_schema='esteira' and table_name='Fluxo' and column_name in ('SuperadoEm','SuperadoPorFluxoId')"))
                .Should().HaveCount(2);
            (await Consulta("select is_nullable from information_schema.columns where table_schema='esteira' and table_name='AcaoBot' and column_name='FatiaCodigo'"))
                .Should().Equal("YES");
            (await Consulta("select column_default from information_schema.columns where table_schema='esteira' and table_name='EtapaFluxo' and column_name='TentativasDeDisparo'"))
                .Should().Equal("0");
        }
    }
}
