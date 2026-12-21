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
    // E8.1 (spec 13, "Dados"): migration expand-only da tabela FatiaExcluida e índice único AplicacaoId+CodigoFatia.
    [Trait("Fatia", "E8")]
    public class MigrationFatiaExcluidaE8Tests(InfraestruturaFixture infra)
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

        [Fact, DisplayName("Expand-only: só cria a tabela FatiaExcluida e seus índices, sem drop, rename nem alter")]
        public void ExpandOnly()
        {
            var tipo = typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "FatiaExcluida_E8" && typeof(Migration).IsAssignableFrom(t));
            var operacoes = ((Migration)Activator.CreateInstance(tipo)!).UpOperations;

            operacoes.OfType<CreateTableOperation>().Select(o => o.Name).Should().BeEquivalentTo("FatiaExcluida");
            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation);
        }

        [Fact, DisplayName("Colunas no banco com tipos, nulabilidade e limites da spec")]
        public async Task ColunasNoBanco()
        {
            (await Consulta("select column_name || ':' || is_nullable || ':' || coalesce(character_maximum_length::text,'-') from information_schema.columns where table_schema='esteira' and table_name='FatiaExcluida' and column_name in ('AplicacaoId','CodigoFatia','SemFlag','IssueDeLimpezaNumero','ExcluidaEm','ExcluidaPorSub','ExcluidaPorNome','MotivoExclusao','PublicId')"))
                .Should().BeEquivalentTo("AplicacaoId:NO:-", "CodigoFatia:NO:-", "SemFlag:NO:-", "IssueDeLimpezaNumero:YES:-", "ExcluidaEm:NO:-",
                    "ExcluidaPorSub:NO:200", "ExcluidaPorNome:NO:200", "MotivoExclusao:NO:2000", "PublicId:NO:-");
        }

        [Fact, DisplayName("Índice único AplicacaoId+CodigoFatia: a segunda exclusão da mesma Fatia viola o banco")]
        public async Task IndiceUnico()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(FatiaExcluidaEntity.Excluir(c.Aplicacao.Id, "B2", true, "sub-1", "Ana", "Fatia não vai mais à produção", T0).Value);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var outra = ContextoDoCadastro.Novo(infra);
            outra.Add(FatiaExcluidaEntity.Excluir(c.Aplicacao.Id, "b2", false, "sub-2", "Bia", "Outro motivo qualquer", T0).Value);
            var acao = async () => await outra.SaveChangesAsync(Ct);

            (await acao.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which.SqlState.Should().Be("23505");
        }

        [Fact, DisplayName("Persiste e relê a FatiaExcluida; número da issue nulo e depois gravado (xmin protege a escrita)")]
        public async Task Persiste()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(FatiaExcluidaEntity.Excluir(c.Aplicacao.Id, "B3", true, "sub-1", "Ana", "Fatia não vai mais à produção", T0).Value);
                await ctx.SaveChangesAsync(Ct);
            }
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var f = await ctx.Set<FatiaExcluidaEntity>().SingleAsync(x => x.AplicacaoId == c.Aplicacao.Id && x.CodigoFatia == "B3", Ct);
                f.IssueDeLimpezaNumero.Should().BeNull();
                f.RegistrarIssueDeLimpeza(99).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var lida = await leitura.Set<FatiaExcluidaEntity>().SingleAsync(x => x.AplicacaoId == c.Aplicacao.Id && x.CodigoFatia == "B3", Ct);
            (lida.SemFlag, lida.IssueDeLimpezaNumero, lida.ExcluidaPorNome, lida.ExcluidaEm).Should().Be((true, (long?)99, "Ana", T0));
        }
    }
}
