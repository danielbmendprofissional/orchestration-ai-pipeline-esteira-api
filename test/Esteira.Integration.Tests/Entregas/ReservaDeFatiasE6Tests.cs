using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;

namespace Esteira.Integration.Tests.Entregas
{
    // E6: a reserva de Fatias na abertura não pode tratar como "em entrega" a Fatia de um Fluxo cancelado numa Entrega ainda Aberta.
    [Trait("Fatia", "E6")]
    public class ReservaDeFatiasE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private async Task<IReadOnlyList<string>> ListarAsync(CenarioDeEntrega c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await new ReservaDeFatias(ctx).TravarEListarEmEntregaAsync(c.Aplicacao.Id, ["B2"], Ct);
        }

        [Fact, DisplayName("Fatia de Fluxo cancelado em Entrega Aberta não conta como em entrega na reserva")]
        public async Task FluxoCanceladoNaoReservaAFatia()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            (await ListarAsync(c)).Should().Contain("B2");

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var entrega = (await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(c.Entrega.PublicId, Ct))!;
                entrega.Fluxos.Single(f => f.Id == c.Fluxo().Id)
                    .Cancelar(DestinoDoCodigo.Absorver, "o negócio não quer mais essa entrega", "s", "n", CenarioDeEntrega.T0.AddMinutes(5))
                    .IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            (await ListarAsync(c)).Should().BeEmpty();
        }
    }
}
