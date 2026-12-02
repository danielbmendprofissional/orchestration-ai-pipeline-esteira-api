using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Data.Fatias;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E4 review r11/r12: o cancelamento da pipeline órfã leva a pipeline na chave de idempotência (índice único real em AcaoBot).
    [Trait("Fatia", "E4")]
    public class CancelamentoOrfaoE4Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("Duas pipelines diferentes no mesmo ambiente não colidem; a mesma pipeline duas vezes é idempotente (uma linha, uma mensagem)")]
        public async Task ChaveComPipeline()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var origem = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, c.Fluxo().Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, c.Pessoa.Id, CenarioDeEntrega.T0).Value;
            var publicador = Substitute.For<IPublishEndpoint>();

            await using var ctx = ContextoDoCadastro.Novo(infra);
            var uow = Substitute.For<IUnitOfWork>();
            uow.SaveChangesAsync().Returns(_ => ctx.SaveChangesAsync(Ct));
            var conclusao = new ConclusaoDaAcaoBot(new AcaoBotRepositorio(ctx), null!, null!, null!, null!, publicador,
                NullLogger<ConclusaoDaAcaoBot>.Instance, null, uow, TimeProvider.System);

            await conclusao.PedirCancelamentoDaPipelineAsync(origem, 111, Ct);
            await conclusao.PedirCancelamentoDaPipelineAsync(origem, 222, Ct);
            await conclusao.PedirCancelamentoDaPipelineAsync(origem, 111, Ct);

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var linhas = await leitura.Set<AcaoBotEntity>().Where(a => a.FluxoId == c.Fluxo().Id && a.Tipo == TipoAcaoBot.CancelarPipeline).ToListAsync(Ct);
            linhas.Select(a => a.PipelineId).Should().BeEquivalentTo([111L, 222L]);
            linhas.Select(a => a.ChaveIdempotencia).Distinct().Should().HaveCount(2);
            await publicador.Received(2).Publish(Arg.Any<Esteira.Application.Fatias.Decisoes.AcaoBotPedida>(), Arg.Any<CancellationToken>());
        }
    }
}
