using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.3 (critérios 6 e 10): PostgreSQL real. O rollback aberto do Projeto, os Fluxos dele com Etapas/Fatias e o índice único (um aberto por Projeto).
    [Trait("Fatia", "E6")]
    public class RollbackRepositorioE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Motivo = "a versão publicada quebrou o checkout";
        private static string Sha(char c) => new(c, 40);

        [Fact, DisplayName("6: ObterAbertoDoProjetoAsync devolve o rollback não encerrado; depois de encerrado o Projeto sai de rollback")]
        public async Task AbertoSomeAoEncerrar()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            var (projetoId, fluxoId) = (c.Projetos[0].Id, c.Fluxo().Id);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var repo = new RollbackRepositorio(ctx);
                (await repo.ObterAbertoDoProjetoAsync(projetoId, Ct)).Should().BeNull();
                await repo.AdicionarAsync(RollbackDoProjetoEntity.Pedir(projetoId, c.Entrega.Id, fluxoId, fluxoId - 1, Sha('a'), Motivo, "s", "n", CenarioDeEntrega.T0).Value, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var repo = new RollbackRepositorio(ctx);
                var aberto = await repo.ObterAbertoDoProjetoAsync(projetoId, Ct);
                aberto.Should().NotBeNull();
                aberto!.Iniciar(CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                aberto.Concluir(CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                aberto.Encerrar(fluxoId + 1, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            (await new RollbackRepositorio(leitura).ObterAbertoDoProjetoAsync(projetoId, Ct)).Should().BeNull();
        }

        [Fact, DisplayName("6: dois rollbacks abertos no mesmo Projeto violam o índice único; em outro Projeto não")]
        public async Task UmAbertoPorProjeto()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 2, "B2");
            RollbackDoProjetoEntity Pedir(int i) => RollbackDoProjetoEntity.Pedir(
                c.Projetos[i].Id, c.Entrega.Id, c.Fluxo(i).Id, c.Fluxo(i).Id - 1, Sha('a'), Motivo, "s", "n", CenarioDeEntrega.T0).Value;

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var repo = new RollbackRepositorio(ctx);
                await repo.AdicionarAsync(Pedir(0), Ct);
                await repo.AdicionarAsync(Pedir(1), Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var duplicado = ContextoDoCadastro.Novo(infra);
            await new RollbackRepositorio(duplicado).AdicionarAsync(Pedir(0), Ct);
            var act = () => duplicado.SaveChangesAsync(Ct);
            await act.Should().ThrowAsync<DbUpdateException>();
        }

        [Fact, DisplayName("10: ListarFluxosDoProjetoAsync traz só os Fluxos do Projeto, com Etapas e Fatias (base do alvo e do contract)")]
        public async Task ListaOsFluxosDoProjetoComEtapasEFatias()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 2, "B2");

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var fluxos = await new RollbackRepositorio(leitura).ListarFluxosDoProjetoAsync(c.Projetos[0].Id, Ct);

            var fluxo = fluxos.Should().ContainSingle().Subject;
            (fluxo.Id, fluxo.ProjetoId).Should().Be((c.Fluxo(0).Id, c.Projetos[0].Id));
            fluxo.Etapas.Should().NotBeEmpty();
            fluxo.Fatias.Select(f => f.CodigoFatia).Should().Equal("B2");
            fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.NaoIniciado);
        }
    }
}
