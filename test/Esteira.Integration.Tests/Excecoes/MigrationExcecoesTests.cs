using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b (spec 04-excecoes.md, "Dados"): migration expand-only, só a tabela Excecao e seus índices.
    [Trait("Fatia", "E2b")]
    public class MigrationExcecoesTests(InfraestruturaFixture infra)
    {
        private static Migration Migracao()
            => (Migration)Activator.CreateInstance(
                typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Excecoes_E2b" && typeof(Migration).IsAssignableFrom(t)))!;

        [Fact, DisplayName("A migration só cria a tabela Excecao e índices: nada é alterado nem removido nas existentes")]
        public void ExpandOnly()
        {
            var operacoes = Migracao().UpOperations;

            operacoes.OfType<CreateTableOperation>().Select(o => o.Name).Should().BeEquivalentTo("Excecao");
            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation || o is EnsureSchemaOperation);
            operacoes.OfType<CreateTableOperation>().Should().OnlyContain(o => o.Schema == "esteira");
            operacoes.OfType<CreateTableOperation>().SelectMany(o => o.ForeignKeys).Should().OnlyContain(fk => fk.PrincipalSchema == "esteira");
        }

        [Fact, DisplayName("A tabela existe no schema esteira com o índice único parcial do pedido pendente")]
        public async Task TabelaEIndice()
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

            (await Consulta("select table_name from information_schema.tables where table_schema = 'esteira'")).Should().Contain("Excecao");
            (await Consulta("select table_name from information_schema.tables where table_schema = 'public'")).Should().BeEmpty();

            var unicos = await Consulta("select indexdef from pg_indexes where schemaname = 'esteira' and tablename = 'Excecao' and indexdef like 'CREATE UNIQUE%'");
            unicos.Should().Contain(d => d.Contains("(\"AplicacaoId\", \"ChaveDoTipo\")") && d.Contains("WHERE") && d.Contains("pendente"));
        }
    }
}
