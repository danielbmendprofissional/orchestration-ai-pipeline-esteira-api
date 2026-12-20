using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.1 (spec 11, "Dados"): migration expand-only, índices únicos (um rollback aberto por Projeto; CancelamentoDeFatia), checks e round-trip.
    [Trait("Fatia", "E6")]
    public class MigrationCancelamentoE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static DateTime T0 => CenarioDeEntrega.T0;
        private static readonly string Sha = new('a', 40);
        private const string Motivo = "motivo de teste do cancelamento";

        private static Migration Migracao()
            => (Migration)Activator.CreateInstance(
                typeof(EsteiraContext).Assembly.GetTypes().Single(t => t.Name == "Cancelamento_E6" && typeof(Migration).IsAssignableFrom(t)))!;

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

        private static async Task<PostgresException> Violacao(EsteiraContext ctx)
        {
            var salvar = async () => await ctx.SaveChangesAsync(Ct);
            return (await salvar.Should().ThrowAsync<DbUpdateException>()).WithInnerException<PostgresException>().Which;
        }

        private static RollbackDoProjetoEntity Rollback(CenarioDeEntrega c)
            => RollbackDoProjetoEntity.Pedir(c.Projetos[0].Id, c.Entrega.Id, c.Fluxo().Id, c.Fluxo().Id, Sha, Motivo, "s", "n", T0).Value;

        [Fact, DisplayName("Expand-only: só cria tabelas/índices, adiciona colunas anuláveis (ou com default) e checks; nada de drop, rename nem alter")]
        public void ExpandOnly()
        {
            var operacoes = Migracao().UpOperations;

            operacoes.Should().OnlyContain(o => o is CreateTableOperation || o is CreateIndexOperation || o is AddColumnOperation || o is AddCheckConstraintOperation);
            operacoes.OfType<AddColumnOperation>().Where(c => !c.IsNullable).Should().OnlyContain(c => c.DefaultValue != null);
            operacoes.OfType<AddColumnOperation>().Select(c => $"{c.Table}.{c.Name}").Should().Contain(
                ["Fluxo.CanceladoEm", "Fluxo.CanceladoPorSub", "Fluxo.CanceladoPorNome", "Fluxo.MotivoCancelamento", "Fluxo.DestinoDoCodigo",
                 "Fluxo.RevertidoEm", "Fluxo.RevertidoPorRollbackId", "Fluxo.DesvinculadaDeEntregaId", "FluxoFatia.ComContract", "AcaoBot.ShaAlvo"]);
            operacoes.OfType<CreateTableOperation>().Select(t => t.Name).Should().BeEquivalentTo("CancelamentoDeFatia", "RollbackDoProjeto");
        }

        [Fact, DisplayName("Índices: CancelamentoDeFatia único por Fluxo+Fatia; RollbackDoProjeto único por Projeto entre os não encerrados")]
        public async Task Indices()
        {
            (await Consulta("select indexdef from pg_indexes where schemaname='esteira' and tablename='CancelamentoDeFatia' and indexdef like 'CREATE UNIQUE%'"))
                .Should().Contain(d => d.Contains("(\"FluxoId\", \"CodigoFatia\")"));
            (await Consulta("select indexdef from pg_indexes where schemaname='esteira' and tablename='RollbackDoProjeto' and indexdef like 'CREATE UNIQUE%'"))
                .Should().Contain(d => d.Contains("(\"ProjetoId\")") && d.Contains("\"EncerradoEm\" IS NULL"));
        }

        [Fact, DisplayName("O banco recusa o segundo rollback não encerrado do mesmo Projeto; encerrado o primeiro, aceita outro")]
        public async Task UmRollbackAbertoPorProjeto()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var primeiro = Rollback(c);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(primeiro);
                await ctx.SaveChangesAsync(Ct);
            }

            await using (var dupla = ContextoDoCadastro.Novo(infra))
            {
                dupla.Add(Rollback(c));
                (await Violacao(dupla)).SqlState.Should().Be("23505");
            }

            await using var depois = ContextoDoCadastro.Novo(infra);
            var aberto = await depois.Set<RollbackDoProjetoEntity>().SingleAsync(r => r.ProjetoId == c.Projetos[0].Id, Ct);
            aberto.Iniciar(T0).IsSuccess.Should().BeTrue();
            aberto.Concluir(T0).IsSuccess.Should().BeTrue();
            aberto.Encerrar(c.Fluxo().Id, T0.AddHours(1)).IsSuccess.Should().BeTrue();
            depois.Add(Rollback(c));
            await depois.SaveChangesAsync(Ct);
        }

        [Fact, DisplayName("O banco recusa dois CancelamentoDeFatia da mesma Fatia no mesmo Fluxo")]
        public async Task CancelamentoDeFatiaUnico()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(CancelamentoDeFatiaEntity.Criar(c.Aplicacao.Id, "B2", c.Fluxo().Id, DestinoDoCodigo.Reverter, Motivo, "s", "n", T0).Value);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var dupla = ContextoDoCadastro.Novo(infra);
            dupla.Add(CancelamentoDeFatiaEntity.Criar(c.Aplicacao.Id, "B2", c.Fluxo().Id, DestinoDoCodigo.Absorver, Motivo, "s", "n", T0).Value);
            (await Violacao(dupla)).SqlState.Should().Be("23505");
        }

        [Fact, DisplayName("Fluxo cancelado e revertido fazem round-trip; destino em texto; ComContract; Ação reverter com ShaAlvo")]
        public async Task RoundTrip()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            var fluxoId = c.Fluxo().Id;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var fluxo = await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo().PublicId, Ct);
                fluxo!.Cancelar(DestinoDoCodigo.Reverter, Motivo, "sub-1", "Beltrana", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
                fluxo.RegistrarReversao(9, T0.AddMinutes(6)).IsSuccess.Should().BeTrue();
                fluxo.PassarParaEntrega(c.Entrega.Id);
                ctx.Add(AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, fluxoId, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1, c.Pessoa.Id, T0, Motivo, shaAlvo: Sha).Value);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            (await leitura.Database.SqlQuery<string>($"SELECT \"DestinoDoCodigo\" AS \"Value\" FROM esteira.\"Fluxo\" WHERE \"Id\" = {fluxoId}").SingleAsync(Ct)).Should().Be("reverter");
            (await leitura.Database.SqlQuery<string>($"SELECT \"Tipo\" AS \"Value\" FROM esteira.\"AcaoBot\" WHERE \"FluxoId\" = {fluxoId}").SingleAsync(Ct)).Should().Be("reverter");
            var lido = await leitura.Set<FluxoEntity>().Include(f => f.Fatias).SingleAsync(f => f.Id == fluxoId, Ct);
            (lido.Cancelado, lido.CanceladoPorNome, lido.MotivoCancelamento, lido.Revertido, lido.RevertidoPorRollbackId, lido.DesvinculadaDeEntregaId)
                .Should().Be((true, "Beltrana", Motivo, true, (long?)9, (long?)c.Entrega.Id));
            lido.Fatias.Single().ComContract.Should().BeFalse();
            (await leitura.Set<AcaoBotEntity>().SingleAsync(a => a.FluxoId == fluxoId, Ct)).ShaAlvo.Should().Be(Sha);
        }

        [Fact, DisplayName("Fatia com ComContract grava e lê true")]
        public async Task ComContractGrava()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var projeto = ProjetoEntity.Criar(c.Aplicacao.Id, ContextoDoCadastro.IdUnico(), "g/pc", "pc", Stack.Dotnet);
                ctx.Add(projeto);
                await ctx.SaveChangesAsync(Ct);
                var entrega = EntregaEntity.Abrir(c.Aplicacao, c.Pessoa,
                    [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("C1", true, ComContract: true)])], T0).Value;
                await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
                await ctx.SaveChangesAsync(Ct);
                c.Entrega = entrega;
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var fluxo = await leitura.Set<FluxoEntity>().Include(f => f.Fatias).SingleAsync(f => f.EntregaId == c.Entrega.Id, Ct);
            fluxo.Fatias.Single().ComContract.Should().BeTrue();
        }

        [Fact, DisplayName("Check: o banco recusa Fluxo com cancelamento pela metade e destino fora de reverter/absorver")]
        public async Task ChecksDoCancelamento()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using var ctx = ContextoDoCadastro.Novo(infra);

            var pelaMetade = async () => await ctx.Database.ExecuteSqlRawAsync(
                $"UPDATE esteira.\"Fluxo\" SET \"CanceladoEm\" = now() WHERE \"Id\" = {c.Fluxo().Id}", Ct);
            (await pelaMetade.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23514");

            var destinoInvalido = async () => await ctx.Database.ExecuteSqlRawAsync(
                $"UPDATE esteira.\"Fluxo\" SET \"CanceladoEm\" = now(), \"CanceladoPorSub\" = 's', \"CanceladoPorNome\" = 'n', \"MotivoCancelamento\" = 'motivo qualquer', \"DestinoDoCodigo\" = 'talvez' WHERE \"Id\" = {c.Fluxo().Id}", Ct);
            (await destinoInvalido.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("23514");
        }
    }
}
