using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Eventos
{
    // E6.4 (critério 13): o webhook da pipeline da Ação `reverter`: success confirma a Ação e chama o rollback (concluido, flag aplicado, próximo da cadeia,
    // LerFlags); failed/canceled falha a Ação e para a cadeia. Nunca toca Etapa, ocupação nem Deploy. Reentrega não repete. Portas substituídas.
    [Trait("Fatia", "E6")]
    public class WebhookRollbackE6Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Caminho = "valuto/api";
        private const long ProjetoId = 72;
        private const long PipelineRollback = 9801;
        private static readonly DateTime T0 = new(2026, 12, 18, 10, 0, 0, DateTimeKind.Utc);

        private readonly IProjetoDoWebhookQuery _projetos = Substitute.For<IProjetoDoWebhookQuery>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IOpcoesDaOrquestracao _opcoesOrq = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly IRollbackDeProducao _rollback = Substitute.For<IRollbackDeProducao>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;
        private readonly AcaoBotEntity _acao;

        public WebhookRollbackE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _opcoes.E1bLigada.Returns(true);
            _opcoesOrq.E7Ligada.Returns(true);
            _opcoesOrq.E6Ligada.Returns(true);
            _projetos.ObterAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(new ProjetoDoWebhook(ProjetoId, Guid.NewGuid(), 7, Guid.NewGuid()));
            _acoes.ListarEmExecucaoPorTipoAsync(Arg.Any<TipoAcaoBot>(), Arg.Any<CancellationToken>()).Returns([]);

            _acao = Nova(1);
            _acoes.ObterPorPipelineAsync(ProjetoId, PipelineRollback, TipoAcaoBot.Reverter, Arg.Any<CancellationToken>()).Returns(_acao);
            _acoes.ObterPorPublicIdAsync(_acao.PublicId, Arg.Any<CancellationToken>()).Returns(_acao);
            _entregas.ObterFluxoParaDisparoAsync(30, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entrega.PublicId));
            _rollback.AoFimDaPipelineAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
        }

        private static AcaoBotEntity Nova(long id)
        {
            var a = Id(AcaoBotEntity.CriarDeFluxo(7, ProjetoId, 30, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1, 3, T0,
                "a versão quebrou o checkout", shaAlvo: new string('a', 40)).Value, id);
            a.Iniciar(T0);
            a.RegistrarPipeline(PipelineRollback);
            return a;
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(90));
        }

        private TratadorDeWebhookGitLab Tratador()
        {
            var progresso = new RegistrarProgressoDaAcao(_acoes, Substitute.For<IAcessoAplicacaoQuery>(), _uow,
                Substitute.For<IAuditoria>(), Substitute.For<IDescarteDoPainel>(), new Relogio(), _eventos);
            var conclusao = new ConclusaoDaAcaoBot(_acoes, Substitute.For<IAplicacaoRepositorio>(), Substitute.For<IProjetoRepositorio>(),
                Substitute.For<IGitLab>(), progresso, Substitute.For<IPublishEndpoint>(), new FakeLogger<ConclusaoDaAcaoBot>());
            return new TratadorDeWebhookGitLab(_projetos, _acoes, conclusao, Substitute.For<IDescarteDoPainel>(), _eventos,
                new FakeLogger<TratadorDeWebhookGitLab>(), _entregas, _uow, _opcoes, new Relogio(),
                opcoesDaOrquestracao: _opcoesOrq, rollbackDeProducao: _rollback);
        }

        private static string Corpo(string status)
            => $$$"""{"object_attributes":{"id":{{{PipelineRollback}}},"status":"{{{status}}}","ref":"fluxo/x","sha":"abc","finished_at":"2026-12-18 11:00:00 UTC"},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

        private async Task Tratar(string status) => (await Tratador().TratarAsync("Pipeline Hook", Corpo(status), Ct)).IsSuccess.Should().BeTrue();

        [Fact, DisplayName("13: success da pipeline rollback chama o rollback (sucesso), confirma a Ação e avisa a Entrega")]
        public async Task Success()
        {
            await Tratar("success");

            await _rollback.Received(1).AoFimDaPipelineAsync(_acao, true, Arg.Any<CancellationToken>());
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _uow.Received(1).SaveChangesAsync();
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(e => e.EntregaId == _entrega.PublicId && e.FluxoId == _fluxo.PublicId), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("13: failed ou canceled chama o rollback (falha), falha a Ação com rollback.pipeline-falhou e avisa a Entrega")]
        [InlineData("failed")]
        [InlineData("canceled")]
        public async Task Falha(string status)
        {
            await Tratar(status);

            await _rollback.Received(1).AoFimDaPipelineAsync(_acao, false, Arg.Any<CancellationToken>());
            _acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _acao.CodigoErro.Should().Be("rollback.pipeline-falhou");
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(e => e.EntregaId == _entrega.PublicId), Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("13: pipeline ainda rodando não conclui nada")]
        [InlineData("running")]
        [InlineData("pending")]
        public async Task EmAndamento(string status)
        {
            await Tratar(status);

            await _rollback.DidNotReceiveWithAnyArgs().AoFimDaPipelineAsync(default!, default, default);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Fact, DisplayName("13: reentrega do webhook (Ação já confirmada) não chama o rollback nem grava de novo")]
        public async Task Reentrega()
        {
            _acao.Confirmar(T0.AddMinutes(10)).IsSuccess.Should().BeTrue();

            await Tratar("success");

            await _rollback.DidNotReceiveWithAnyArgs().AoFimDaPipelineAsync(default!, default, default);
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("13: com a flag desligada (sem Features:E6, com E7) o webhook não trata a pipeline de rollback")]
        public async Task SemFlag()
        {
            _opcoesOrq.E6Ligada.Returns(false);

            await Tratar("success");

            await _rollback.DidNotReceiveWithAnyArgs().AoFimDaPipelineAsync(default!, default, default);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Fact, DisplayName("13: corrida com outro webhook (conflito ao gravar) descarta o rastreio e responde sem erro")]
        public async Task Corrida()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new ConcorrenciaOtimistaException());
            _acoes.ObterPorPipelineAsync(ProjetoId, PipelineRollback, TipoAcaoBot.Reverter, Arg.Any<CancellationToken>())
                .Returns(_acao, Confirmada());

            await Tratar("success");

            _uow.Received(1).DescartarRastreamento();
        }

        private AcaoBotEntity Confirmada()
        {
            var vencedora = Nova(1);
            vencedora.Confirmar(T0.AddMinutes(10));
            return vencedora;
        }

        [Fact, DisplayName("13: falha inesperada ao concluir descarta o rastreio e o webhook responde 503 (o GitLab reentrega)")]
        public async Task FalhaInesperadaPedeReentrega()
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw new InvalidOperationException("banco fora"));

            var r = await Tratador().TratarAsync("Pipeline Hook", Corpo("success"), Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Type.Should().Be(TipoErro.Unavailable);
            _uow.Received().DescartarRastreamento();
        }

        [Fact, DisplayName("13: recusa do rollback não confirma a Ação nem grava")]
        public async Task RecusaDoRollback()
        {
            _rollback.AoFimDaPipelineAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("rollback.transicao-invalida", "x", TipoErro.Conflict)));

            await Tratar("success");

            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
            await _uow.DidNotReceive().SaveChangesAsync();
        }
    }
}
