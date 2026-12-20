using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Esteira.Integration.Tests.Entregas
{
    // E7b.1 (spec 12, "Dados" e critério 5): migration expand-only da LiberacaoDaFatia e persistência do estado `excluida`.
    [Trait("Fatia", "E7b")]
    public class MigrationAguardandoLiberacaoE7bTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static DateTime T0 => CenarioDeEntrega.T0;

        private async Task<List<string>> Consulta(string sql)
        {
            await using var conexao = new NpgsqlConnection(infra.ConnectionString);
            await conexao.OpenAsync(Ct);
            await using var cmd = new NpgsqlCommand(sql, conexao);
            var l = new List<string>();
            await using var r = await cmd.ExecuteReaderAsync(Ct);
            while (await r.ReadAsync(Ct)) l.Add(r.GetString(0));
            return l;
        }

        [Fact, DisplayName("Expand-only: só adiciona colunas à LiberacaoDaFatia, sem drop nem rename")]
        public void ExpandOnly()
        {
            var tipo = typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "AguardandoLiberacao_E7b" && typeof(Migration).IsAssignableFrom(t));
            var operacoes = ((Migration)Activator.CreateInstance(tipo)!).UpOperations;

            operacoes.OfType<AddColumnOperation>().Select(c => $"{c.Table}.{c.Name}").Should().BeEquivalentTo(
                "LiberacaoDaFatia.CriadaEm", "LiberacaoDaFatia.LiberadaDepois", "LiberacaoDaFatia.ExcluidaEm",
                "LiberacaoDaFatia.ExcluidaPorSub", "LiberacaoDaFatia.ExcluidaPorNome", "LiberacaoDaFatia.MotivoExclusao");
            operacoes.Should().OnlyContain(o => o is AddColumnOperation || o is SqlOperation);
            operacoes.OfType<AddColumnOperation>().Where(c => !c.IsNullable).Should().OnlyContain(c => c.DefaultValue != null || c.DefaultValueSql != null);
        }

        [Fact, DisplayName("Colunas novas existem no banco com os tipos e limites da spec")]
        public async Task ColunasNoBanco()
        {
            (await Consulta("select column_name || ':' || is_nullable || ':' || coalesce(character_maximum_length::text,'-') from information_schema.columns where table_schema='esteira' and table_name='LiberacaoDaFatia' and column_name in ('CriadaEm','LiberadaDepois','ExcluidaEm','ExcluidaPorSub','ExcluidaPorNome','MotivoExclusao')"))
                .Should().BeEquivalentTo("CriadaEm:NO:-", "LiberadaDepois:NO:-", "ExcluidaEm:YES:-", "ExcluidaPorSub:YES:200", "ExcluidaPorNome:YES:200", "MotivoExclusao:YES:2000");
        }

        [Fact, DisplayName("Backfill de CriadaEm: decidida usa a data da decisão; aguardando sem decisão usa a abertura da Entrega (nunca now())")]
        public async Task BackfillDeCriadaEm()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var decidida = LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B2", false, T0);
                decidida.Decidir("sub-1", "Ana", T0.AddDays(2)).IsSuccess.Should().BeTrue();
                ctx.AddRange(decidida, LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B3", false, T0));
                await ctx.SaveChangesAsync(Ct);
            }

            var tipo = typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "AguardandoLiberacao_E7b" && typeof(Migration).IsAssignableFrom(t));
            var backfill = ((Migration)Activator.CreateInstance(tipo)!).UpOperations.OfType<SqlOperation>().Select(o => o.Sql).ToList();

            // Dentro de uma transação desfeita ao final: o UPDATE da migration alcança a tabela inteira e não pode mexer nas linhas de outros testes.
            await using var conexao = new NpgsqlConnection(infra.ConnectionString);
            await conexao.OpenAsync(Ct);
            await using var tx = await conexao.BeginTransactionAsync(Ct);
            await using (var zera = new NpgsqlCommand($"UPDATE esteira.\"LiberacaoDaFatia\" SET \"CriadaEm\" = '2000-01-01T00:00:00Z' WHERE \"EntregaId\" = {c.Entrega.Id}", conexao, tx))
                await zera.ExecuteNonQueryAsync(Ct);
            foreach (var sql in backfill)
                await using (var cmd = new NpgsqlCommand(sql, conexao, tx))
                    await cmd.ExecuteNonQueryAsync(Ct);

            var lidas = new Dictionary<string, DateTime>();
            await using (var le = new NpgsqlCommand($"SELECT \"CodigoFatia\", \"CriadaEm\" FROM esteira.\"LiberacaoDaFatia\" WHERE \"EntregaId\" = {c.Entrega.Id}", conexao, tx))
            await using (var r = await le.ExecuteReaderAsync(Ct))
                while (await r.ReadAsync(Ct))
                    lidas[r.GetString(0)] = r.GetDateTime(1);
            await using var abertura = new NpgsqlCommand($"SELECT \"AbertaEm\" FROM esteira.\"Entrega\" WHERE \"Id\" = {c.Entrega.Id}", conexao, tx);
            var abertaEm = (DateTime)(await abertura.ExecuteScalarAsync(Ct))!;
            await tx.RollbackAsync(Ct);

            lidas["B2"].Should().Be(T0.AddDays(2));
            lidas["B3"].Should().Be(abertaEm);
        }

        [Fact, DisplayName("Fatia excluída persiste como 'excluida' com motivo e quem; LiberadaDepois e CriadaEm voltam")]
        public async Task ExcluidaPersiste()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var l = LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B2", false, T0);
                l.Excluir("sub-1", "Ana", "Fatia não vai mais à produção", T0.AddDays(1)).IsSuccess.Should().BeTrue();
                var d = LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B3", false, T0);
                d.LiberarDepois("sub-1", "Ana", T0.AddDays(2)).IsSuccess.Should().BeTrue();
                ctx.AddRange(l, d);
                await ctx.SaveChangesAsync(Ct);
            }

            (await Consulta($"select \"CodigoFatia\" || '|' || \"Estado\" || '|' || \"LiberadaDepois\" || '|' || coalesce(\"MotivoExclusao\",'-') from esteira.\"LiberacaoDaFatia\" where \"EntregaId\"={c.Entrega.Id} order by 1"))
                .Should().Equal("B2|excluida|false|Fatia não vai mais à produção", "B3|liberando|true|-");
            await using var leitura = ContextoDoCadastro.Novo(infra);
            var b2 = await leitura.Set<LiberacaoDaFatiaEntity>().SingleAsync(x => x.EntregaId == c.Entrega.Id && x.CodigoFatia == "B2", Ct);
            (b2.Estado, b2.CriadaEm, b2.ExcluidaPorNome).Should().Be((EstadoLiberacao.Excluida, T0, "Ana"));
        }
    }
}
