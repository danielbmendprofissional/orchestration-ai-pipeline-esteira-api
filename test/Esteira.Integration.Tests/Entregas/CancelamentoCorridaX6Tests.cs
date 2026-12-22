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
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Esteira.Integration.Tests.Entregas
{
    // X6.2 (critérios 5 e 6): o pedido de cancelamento com o outbox real do MassTransit no PostgreSQL real.
    // O host não é iniciado: a publicação só entra no rastreio do EsteiraContext e vai para o banco no SaveChanges.
    // As linhas do outbox podem ser entregues (e apagadas) pelo host de outro teste, então a contagem é do que cada SaveChanges gravou.
    [Trait("Fatia", "X6")]
    public class CancelamentoCorridaX6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static List<OutboxMessage> Pendentes(EsteiraContext ctx)
            => ctx.ChangeTracker.Entries<OutboxMessage>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();

        // UnitOfWork real, com um gancho antes da gravação (barreira ou corrida) e o registro do que foi junto.
        private sealed class UnitOfWorkObservado(EsteiraContext ctx, Func<Task> antes) : IUnitOfWork
        {
            private readonly Esteira.Data.Common.Persistence.UnitOfWork _real = new(ctx);
            public List<OutboxMessage> Publicadas { get; } = [];
            public bool Gravou { get; private set; }

            public async Task<int> SaveChangesAsync()
            {
                Publicadas.AddRange(Pendentes(ctx));
                await antes();
                var linhas = await _real.SaveChangesAsync();
                Gravou = true;
                return linhas;
            }

            public Task BeginTransactionAsync() => _real.BeginTransactionAsync();
            public Task CommitAsync() => _real.CommitAsync();
            public Task RollbackAsync() => _real.RollbackAsync();
            public void DescartarRastreamento() => _real.DescartarRastreamento();
            public void Descartar(params object[] entidades) => _real.Descartar(entidades);
        }

        private static ConclusaoDaAcaoBot Conclusao(EsteiraContext ctx, IPublishEndpoint publicador, IUnitOfWork uow)
            => new(new AcaoBotRepositorio(ctx), null!, null!, null!, null!, publicador,
                NullLogger<ConclusaoDaAcaoBot>.Instance, null, uow, TimeProvider.System);

        private IHost Host() => HostDeTeste.Criar(infra, HostDeTeste.AmbienteUnico());

        private async Task<(CenarioDeEntrega Cenario, AcaoBotEntity Origem)> SemearAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var origem = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, c.Fluxo().Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, c.Pessoa.Id, CenarioDeEntrega.T0).Value;
            await using var semeadura = ContextoDoCadastro.Novo(infra);
            await new AcaoBotRepositorio(semeadura).AdicionarAsync(origem, Ct);
            await semeadura.SaveChangesAsync(Ct);
            return (c, origem);
        }

        [Fact, DisplayName("5: duas execuções simultâneas pedem o mesmo cancelamento: uma Ação, uma mensagem de outbox, e a outra segue sem erro")]
        public async Task DuasSimultaneas_UmaAcaoUmaMensagem()
        {
            var (c, origem) = await SemearAsync();
            using var host = Host();
            using var barreira = new Barrier(2);

            async Task<UnitOfWorkObservado> ExecutarAsync()
            {
                await using var escopo = host.Services.CreateAsyncScope();
                var ctx = escopo.ServiceProvider.GetRequiredService<EsteiraContext>();
                var minha = (await new AcaoBotRepositorio(ctx).ObterPorPublicIdAsync(origem.PublicId, Ct))!;
                var uow = new UnitOfWorkObservado(ctx, () =>
                {
                    barreira.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();
                    return Task.CompletedTask;
                });

                await Conclusao(ctx, escopo.ServiceProvider.GetRequiredService<IPublishEndpoint>(), uow)
                    .PedirCancelamentoDaPipelineAsync(minha, 555, Ct);

                Pendentes(ctx).Should().BeEmpty("a mensagem da Ação perdida não pode ir no próximo SaveChanges");
                await ctx.SaveChangesAsync(Ct);
                return uow;
            }

            var execucoes = await Task.WhenAll(Task.Run(ExecutarAsync, Ct), Task.Run(ExecutarAsync, Ct));

            execucoes.Should().OnlyContain(u => u.Publicadas.Count == 1);
            execucoes.Should().ContainSingle(u => u.Gravou);
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var cancelamentos = await leitura.Set<AcaoBotEntity>()
                .Where(a => a.FluxoId == c.Fluxo().Id && a.Tipo == TipoAcaoBot.CancelarPipeline).ToListAsync(Ct);
            var acao = cancelamentos.Should().ContainSingle().Subject;
            execucoes.Single(u => u.Gravou).Publicadas[0].Body.Should().Contain(acao.PublicId.ToString());
        }

        [Fact, DisplayName("5: violação de outro índice na mesma gravação sobe como erro")]
        public async Task OutroIndice_Sobe()
        {
            var (c, origem) = await SemearAsync();
            using var host = Host();
            await using var escopo = host.Services.CreateAsyncScope();
            var ctx = escopo.ServiceProvider.GetRequiredService<EsteiraContext>();
            // Outra Aplicação com a mesma sigla pendente no contexto: a gravação viola o índice dela, não o da chave.
            ctx.Add(AplicacaoEntity.Criar("Repetida", c.Aplicacao.Sigla, ContextoDoCadastro.IdUnico(), ContextoDoCadastro.SiglaUnica()).Value);

            var pedir = () => Conclusao(ctx, escopo.ServiceProvider.GetRequiredService<IPublishEndpoint>(), new Esteira.Data.Common.Persistence.UnitOfWork(ctx))
                .PedirCancelamentoDaPipelineAsync(origem, 555, Ct);

            (await pedir.Should().ThrowAsync<ViolacaoDeUnicidadeException>())
                .Which.Restricao.Should().NotBe("IX_AcaoBot_ChaveIdempotencia");
        }

        [Fact, DisplayName("6: descartar o pedido repetido mantém as demais mensagens de outbox pendentes do mesmo contexto")]
        public async Task PedidoRepetido_MantemAsOutrasMensagens()
        {
            var (c, origem) = await SemearAsync();
            using var host = Host();
            await using var escopo = host.Services.CreateAsyncScope();
            var ctx = escopo.ServiceProvider.GetRequiredService<EsteiraContext>();
            var publicador = escopo.ServiceProvider.GetRequiredService<IPublishEndpoint>();

            var outraAcao = Guid.NewGuid();
            await publicador.Publish(new AcaoBotPedida(outraAcao, "disparar-fluxo", string.Empty, "outra"), Ct);

            // Outra execução grava o mesmo cancelamento entre a checagem da chave e a gravação desta.
            var uow = new UnitOfWorkObservado(ctx, async () =>
            {
                await using var vencedor = ContextoDoCadastro.Novo(infra);
                var mesmo = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projetos[0].Id, c.Fluxo().Id, TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 0, c.Pessoa.Id, CenarioDeEntrega.T0, null, 555).Value;
                await new AcaoBotRepositorio(vencedor).AdicionarAsync(mesmo, Ct);
                await vencedor.SaveChangesAsync(Ct);
            });

            await Conclusao(ctx, publicador, uow).PedirCancelamentoDaPipelineAsync(origem, 555, Ct);

            uow.Gravou.Should().BeFalse();
            uow.Publicadas.Should().HaveCount(2);
            Pendentes(ctx).Should().ContainSingle().Which.Body.Should().Contain(outraAcao.ToString());
            await ctx.SaveChangesAsync(Ct);
        }
    }
}
