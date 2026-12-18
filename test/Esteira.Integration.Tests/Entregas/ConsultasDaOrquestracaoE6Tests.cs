using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.1 (critério 16): Fluxo cancelado fora das consultas da orquestração (Superado no qa, Fluxo parado).
    [Trait("Fatia", "E6")]
    public class ConsultasDaOrquestracaoE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("16: Fluxo cancelado não é candidato a Superado no qa nem conta como Fluxo parado")]
        public async Task CanceladoForaDasConsultas()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var projeto = c.Projetos[0].Id;
            var fluxoId = c.Fluxo().Id;

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo().PublicId, Ct))!;
                fluxo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(2, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Hml).AplicarStatusDaPipeline("failed", CenarioDeEntrega.T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
                var consultas = new ConsultasDaOrquestracao(ctx);
                (await consultas.ObterFluxoParadoAsync([projeto], Ct)).Should().NotBeNull();
                (await consultas.ListarEntregasAbertasComFluxosAnterioresAsync(projeto, fluxoId + 1, Ct)).Should().ContainSingle(e => e.Id == c.Entrega.Id);

                fluxo.Cancelar(DestinoDoCodigo.Absorver, "motivo de teste do cancelamento", "s", "n", CenarioDeEntrega.T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var depois = ContextoDoCadastro.Novo(infra);
            var q = new ConsultasDaOrquestracao(depois);
            (await q.ObterFluxoParadoAsync([projeto], Ct)).Should().BeNull();
            (await q.ListarEntregasAbertasComFluxosAnterioresAsync(projeto, fluxoId + 1, Ct)).Should().NotContain(e => e.Id == c.Entrega.Id);
        }
    }
}
