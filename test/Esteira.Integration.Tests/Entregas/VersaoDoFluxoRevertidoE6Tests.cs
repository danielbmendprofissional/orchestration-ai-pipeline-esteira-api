using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.4 (critério 15, ADR-0023): PostgreSQL real. O número da versão nunca volta: a lista de versões que o orquestrador usa para sortear a próxima
    // traz também a do Fluxo revertido (a próxima sai da maior já publicada).
    [Trait("Fatia", "E6")]
    public class VersaoDoFluxoRevertidoE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("15: o Fluxo revertido continua na lista de versões do Projeto (a próxima sai da maior, inclusive a revertida)")]
        public async Task VersaoRevertidaContinuaNaLista()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            var (projetoId, fluxoId) = (c.Projetos[0].Id, c.Fluxo().Id);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var fluxo = await ctx.Set<FluxoEntity>().FindAsync([fluxoId], Ct);
                fluxo!.AtribuirVersao(VersaoPublicada.Criar("1.2.0").Value).IsSuccess.Should().BeTrue();
                fluxo.RegistrarReversao(1, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var versoes = await new EntregaRepositorio(leitura).ListarVersoesDoProjetoAsync(projetoId, Ct);

            versoes.Should().Contain("1.2.0");
        }
    }
}
