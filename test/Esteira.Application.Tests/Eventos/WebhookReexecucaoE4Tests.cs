using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Eventos
{
    // E4 review (achado 1): a pipeline da Reexecução que termina em falha/cancelada antes de chegar à Etapa (esteira-abrir) solta a trava:
    // a Ação `reexecutar` Confirmada vira Falhou e a Etapa pode ser reexecutada de novo.
    [Trait("Fatia", "E4")]
    public class WebhookReexecucaoE4Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Caminho = "valuto/api";
        private const long ProjetoId = 72;
        private const long PipelineNova = 777;
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddMinutes(30));
        }

        private readonly IProjetoDoWebhookQuery _projetos = Substitute.For<IProjetoDoWebhookQuery>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly AcaoBotEntity _reexecucao;

        public WebhookReexecucaoE4Tests()
        {
            _orquestrador.Ativo.Returns(true);
            _projetos.ObterAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(new ProjetoDoWebhook(ProjetoId, Guid.NewGuid(), 7, Guid.NewGuid()));
            _acoes.ListarEmExecucaoPorTipoAsync(Arg.Any<TipoAcaoBot>(), Arg.Any<CancellationToken>()).Returns([]);
            _reexecucao = AcaoBotEntity.CriarDeFluxo(7, ProjetoId, 30, TipoAcaoBot.Reexecutar, AmbienteDeploy.Hml, 1, 3, T0).Value;
            _reexecucao.Iniciar(T0).IsSuccess.Should().BeTrue();
            _reexecucao.RegistrarPipeline(PipelineNova);
            _reexecucao.Confirmar(T0).IsSuccess.Should().BeTrue();
            _acoes.ObterReexecucaoConfirmadaPorPipelineAsync(ProjetoId, PipelineNova, Arg.Any<CancellationToken>()).Returns(_reexecucao);
        }

        private TratadorDeWebhookGitLab Tratador(bool e4 = true)
        {
            _orquestrador.Ativo.Returns(e4);
            var progresso = new RegistrarProgressoDaAcao(_acoes, Substitute.For<IAcessoAplicacaoQuery>(), _uow,
                Substitute.For<IAuditoria>(), Substitute.For<IDescarteDoPainel>(), new Relogio(), _eventos);
            var conclusao = new ConclusaoDaAcaoBot(_acoes, Substitute.For<IAplicacaoRepositorio>(), Substitute.For<IProjetoRepositorio>(),
                Substitute.For<IGitLab>(), progresso, Substitute.For<IPublishEndpoint>(), new FakeLogger<ConclusaoDaAcaoBot>());
            return new TratadorDeWebhookGitLab(_projetos, _acoes, conclusao, Substitute.For<IDescarteDoPainel>(), _eventos,
                new FakeLogger<TratadorDeWebhookGitLab>(), unitOfWork: _uow, relogio: new Relogio(), orquestrador: _orquestrador);
        }

        private static string Corpo(string status, long id = PipelineNova)
            => $$$"""{"object_attributes":{"id":{{{id}}},"status":"{{{status}}}","ref":"fluxo","sha":"abc"},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

        [Theory, DisplayName("review E4 (1): pipeline da Reexecução que termina failed/canceled solta a trava (Ação vira Falhou) e grava")]
        [InlineData("failed")]
        [InlineData("canceled")]
        public async Task FalhaOuCanceladaSolta(string status)
        {
            var r = await Tratador().TratarAsync(TratadorDeWebhookGitLab.EventoPipeline, Corpo(status), Ct);

            r.IsSuccess.Should().BeTrue();
            _reexecucao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _reexecucao.CodigoErro.Should().Be("reexecucao.pipeline-falhou");
            await _uow.Received(1).SaveChangesAsync();
        }

        [Theory, DisplayName("review E4 (1): status que não é terminal ruim (running, success), outra pipeline ou E4 desligada não soltam nada")]
        [InlineData("running", 777L, true)]
        [InlineData("success", 777L, true)]
        [InlineData("failed", 999L, true)]
        [InlineData("failed", 777L, false)]
        public async Task NaoSolta(string status, long pipeline, bool e4)
        {
            var r = await Tratador(e4).TratarAsync(TratadorDeWebhookGitLab.EventoPipeline, Corpo(status, pipeline), Ct);

            r.IsSuccess.Should().BeTrue();
            _reexecucao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _uow.DidNotReceive().SaveChangesAsync();
        }
    }
}
