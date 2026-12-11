using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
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
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Eventos
{
    // E4b.5 (critério 12): o webhook da pipeline do `rotulo` grava RotuladoEm / RotuloFalhouEm no Fluxo da Ação `rotular`,
    // sem tocar a Etapa prd, a ocupação nem a Entrega.
    [Trait("Fatia", "E4b")]
    public class WebhookRotuloE4bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Caminho = "valuto/api";
        private const long ProjetoId = 72;
        private const long PipelineRotulo = 9501;
        private static readonly DateTime T0 = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime Fim = new(2026, 12, 1, 11, 0, 0, DateTimeKind.Utc);

        private readonly IProjetoDoWebhookQuery _projetos = Substitute.For<IProjetoDoWebhookQuery>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly IOpcoesDaOrquestracao _opcoesOrq = Substitute.For<IOpcoesDaOrquestracao>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly IOrquestradorDoFluxo _orquestrador = Substitute.For<IOrquestradorDoFluxo>();
        private readonly IConsultasDaOrquestracao _consultas = Substitute.For<IConsultasDaOrquestracao>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;
        private readonly Guid _aplicacaoPublica = Guid.NewGuid();

        public WebhookRotuloE4bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var pessoa = Id(PessoaEntity.Criar("sub-1", "Fulano", "f@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, Caminho, "api", Stack.Dotnet), ProjetoId);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);
            foreach (var (etapa, i) in _fluxo.Etapas.Select((e, i) => (e, i)))
                Id(etapa, 300 + i);
            _fluxo.RegistrarSha("0123456789abcdef0123456789abcdef01234567");
            _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value);
            _fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, T0);
            _fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(5));

            _opcoes.E1bLigada.Returns(true);
            _opcoesOrq.E4bLigada.Returns(true);
            _orquestrador.Ativo.Returns(true);
            _projetos.ObterAtivoAsync(Caminho, Arg.Any<CancellationToken>()).Returns(new ProjetoDoWebhook(ProjetoId, Guid.NewGuid(), 7, _aplicacaoPublica));
            _acoes.ListarEmExecucaoPorTipoAsync(Arg.Any<TipoAcaoBot>(), Arg.Any<CancellationToken>()).Returns([]);

            var acao = Id(AcaoBotEntity.CriarDeFluxo(7, ProjetoId, 30, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, 0, 3, T0.AddMinutes(6)).Value, 1);
            acao.RegistrarPipeline(PipelineRotulo);
            _acoes.ObterRotularPorPipelineAsync(ProjetoId, PipelineRotulo, Arg.Any<CancellationToken>()).Returns(acao);
            _entregas.ObterFluxoParaDisparoAsync(30, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entrega.PublicId));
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
                orquestrador: _orquestrador, consultas: _consultas, ocupacoes: _ocupacoes, opcoesDaOrquestracao: _opcoesOrq);
        }

        private static string Corpo(string status)
            => $$$"""{"object_attributes":{"id":{{{PipelineRotulo}}},"status":"{{{status}}}","ref":"fluxo/x","sha":"abc","finished_at":"2026-12-01 11:00:00 UTC"},"project":{"path_with_namespace":"{{{Caminho}}}"}}""";

        private async Task Tratar(string status) => (await Tratador().TratarAsync("Pipeline Hook", Corpo(status), Ct)).IsSuccess.Should().BeTrue();

        private async Task PrdOcupacaoEntregaIntactas()
        {
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Concluido);
            await _orquestrador.DidNotReceiveWithAnyArgs().AoLiberarAsync(default!, default, default, default);
            await _orquestrador.DidNotReceiveWithAnyArgs().AoConcluirProducaoAsync(default!, default, default);
            await _ocupacoes.DidNotReceiveWithAnyArgs().ReservarAsync(default, default, default, default, default);
            _entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);
        }

        [Fact, DisplayName("12: success da pipeline do rotulo grava RotuladoEm, sem mexer na prd, na ocupação nem na Entrega")]
        public async Task Success_GravaRotuladoEm()
        {
            await Tratar("success");

            _fluxo.RotuladoEm.Should().Be(Fim);
            _fluxo.RotuloFalhouEm.Should().BeNull();
            await _uow.Received(1).SaveChangesAsync();
            await _eventos.Received(1).PublicarAsync(Arg.Is<EntregaAtualizada>(e => e.EntregaId == _entrega.PublicId && e.FluxoId == _fluxo.PublicId), Arg.Any<CancellationToken>());
            await PrdOcupacaoEntregaIntactas();
        }

        [Theory, DisplayName("12: falha tardia de uma tentativa antiga (já reaplicada) não grava nada (success tardio vale: o rótulo foi aplicado)")]
        [InlineData("failed")]
        [InlineData("canceled")]
        public async Task TentativaAntiga_Ignorada(string status)
        {
            _fluxo.PrepararReaplicacaoDoRotulo(acaoFalhou: true).IsSuccess.Should().BeTrue();
            _fluxo.TentativasDeRotulo.Should().Be(1);

            await Tratar(status);

            _fluxo.RotuloFalhouEm.Should().BeNull();
            _fluxo.RotuladoEm.Should().BeNull();
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Theory, DisplayName("12: failed/canceled da pipeline do rotulo grava RotuloFalhouEm, sem mexer na prd, na ocupação nem na Entrega")]
        [InlineData("failed")]
        [InlineData("canceled")]
        public async Task Falha_GravaRotuloFalhouEm(string status)
        {
            await Tratar(status);

            _fluxo.RotuloFalhouEm.Should().Be(Fim);
            _fluxo.RotuladoEm.Should().BeNull();
            await _uow.Received(1).SaveChangesAsync();
            await PrdOcupacaoEntregaIntactas();
        }

        [Fact, DisplayName("12: webhook repetido e fora de ordem não corrompe (success mantém a primeira data; falha tardia não desfaz o sucesso)")]
        public async Task Repetido_ForaDeOrdem()
        {
            await Tratar("success");
            await Tratar("success");
            await Tratar("failed");

            _fluxo.RotuladoEm.Should().Be(Fim);
            _fluxo.RotuloFalhouEm.Should().BeNull();
            await PrdOcupacaoEntregaIntactas();
        }

        [Fact, DisplayName("12: status intermediário (running) não grava nada")]
        public async Task EmAndamento_NaoGrava()
        {
            await Tratar("running");

            _fluxo.RotuladoEm.Should().BeNull();
            _fluxo.RotuloFalhouEm.Should().BeNull();
            await _uow.DidNotReceive().SaveChangesAsync();
        }

        [Fact, DisplayName("12: Features:E4b desligado, o webhook do rotulo não grava nada")]
        public async Task FlagDesligada_NaoGrava()
        {
            _opcoesOrq.E4bLigada.Returns(false);

            await Tratar("success");

            _fluxo.RotuladoEm.Should().BeNull();
            await _uow.DidNotReceive().SaveChangesAsync();
        }
    }
}
