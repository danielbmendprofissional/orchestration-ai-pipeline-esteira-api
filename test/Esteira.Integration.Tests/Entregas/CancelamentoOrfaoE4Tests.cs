using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Data.Common.Persistence;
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
    [Trait("Fatia", "X6")]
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

        [Fact, DisplayName("E4 review r15: UnitOfWork.Descartar solta só as entidades dadas e a mensagem de outbox pendente; outra entidade nova sem relação e o que já estava salvo permanecem")]
        public async Task Descartar_SoltaSoOsDadosEOOutbox()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var uow = new Esteira.Data.Common.Persistence.UnitOfWork(ctx);
            var repositorio = new AcaoBotRepositorio(ctx);
            var salva = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, c.Fluxo().Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, c.Pessoa.Id, CenarioDeEntrega.T0).Value;
            await repositorio.AdicionarAsync(salva, Ct);
            await ctx.SaveChangesAsync(Ct);
            var cancelar = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, c.Fluxo().Id, TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 0, c.Pessoa.Id, CenarioDeEntrega.T0, null, 321).Value;
            var semRelacao = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, c.Fluxo().Id, TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 0, c.Pessoa.Id, CenarioDeEntrega.T0, null, 654).Value;
            await repositorio.AdicionarAsync(cancelar, Ct);
            await repositorio.AdicionarAsync(semRelacao, Ct);
            var outbox = new MassTransit.EntityFrameworkCoreIntegration.OutboxMessage { MessageId = Guid.NewGuid(), Body = $$"""{"acaoId":"{{cancelar.PublicId}}"}""", ContentType = "application/json", MessageType = "x" };
            ctx.Add(outbox);

            uow.Descartar(cancelar);

            ctx.Entry(cancelar).State.Should().Be(EntityState.Detached);
            ctx.Entry(outbox).State.Should().Be(EntityState.Detached);
            ctx.Entry(semRelacao).State.Should().Be(EntityState.Added);
            ctx.Entry(salva).State.Should().Be(EntityState.Unchanged);
        }

        [Fact, DisplayName("E4 review r14: duas execuções pedem o mesmo cancelamento ao mesmo tempo (PostgreSQL real): uma grava, a outra trata como já pedido e a Ação que ela segura continua rastreada e utilizável")]
        public async Task CorridaDaChave_UmaGrava_AOutraContinuaUtilizavel()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var origem = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, c.Fluxo().Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, c.Pessoa.Id, CenarioDeEntrega.T0).Value;
            await using (var semeadura = ContextoDoCadastro.Novo(infra))
            {
                await new AcaoBotRepositorio(semeadura).AdicionarAsync(origem, Ct);
                await semeadura.SaveChangesAsync(Ct);
            }

            using var barreira = new Barrier(2);
            async Task<(EsteiraContext Ctx, AcaoBotEntity Acao)> ExecutarAsync()
            {
                var ctx = ContextoDoCadastro.Novo(infra);
                var repositorio = new AcaoBotRepositorio(ctx);
                var minha = (await repositorio.ObterPorPublicIdAsync(origem.PublicId, Ct))!;
                var publicador = Substitute.For<IPublishEndpoint>();
                // Os dois já conferiram que a chave não existe; só então gravam (as duas gravações disputam o índice único).
                publicador.Publish(Arg.Any<Esteira.Application.Fatias.Decisoes.AcaoBotPedida>(), Arg.Any<CancellationToken>())
                    .Returns(_ => { barreira.SignalAndWait(TimeSpan.FromSeconds(30)); return Task.CompletedTask; });
                var conclusao = new ConclusaoDaAcaoBot(repositorio, null!, null!, null!, null!, publicador,
                    NullLogger<ConclusaoDaAcaoBot>.Instance, null, new Esteira.Data.Common.Persistence.UnitOfWork(ctx), TimeProvider.System);

                await conclusao.PedirCancelamentoDaPipelineAsync(minha, 555, Ct);
                return (ctx, minha);
            }

            var resultados = await Task.WhenAll(Task.Run(ExecutarAsync, Ct), Task.Run(ExecutarAsync, Ct));

            try
            {
                foreach (var (ctx, acao) in resultados)
                {
                    ctx.Entry(acao).State.Should().Be(EntityState.Unchanged, "a Ação do executor não pode ser solta pelo descarte do cancelamento perdido");
                    acao.RegistrarPipeline(9001);
                    await ctx.SaveChangesAsync(Ct);   // a confirmação do executor ainda grava nela
                }

                await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
                (await leitura.Set<AcaoBotEntity>().CountAsync(a => a.FluxoId == c.Fluxo().Id && a.Tipo == TipoAcaoBot.CancelarPipeline, Ct)).Should().Be(1);
                (await leitura.Set<AcaoBotEntity>().SingleAsync(a => a.Id == origem.Id, Ct)).PipelineId.Should().Be(9001);
            }
            finally
            {
                foreach (var (ctx, _) in resultados)
                    await ctx.DisposeAsync();
            }
        }
    }
}
