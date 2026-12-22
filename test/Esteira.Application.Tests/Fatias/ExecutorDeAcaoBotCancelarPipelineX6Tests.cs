using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // X6.2 (critérios 3, 4, 5 e 7): tag do Fluxo não vivo, log do erro definitivo, índice do pedido de cancelamento e código único do Projeto.
    [Trait("Fatia", "X6")]
    public class ExecutorDeAcaoBotCancelarPipelineX6Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5;
        private const long PessoaId = 9;
        private const long ProjetoId = 71;
        private const long ProjetoGitLabId = 7101;
        private const long FluxoId = 100;
        private const string Grupo = "valuto";
        private const long PipelineDaAcao = 7001;
        private const long PipelineDaEtapa = 4711;
        private static readonly DateTime Agora = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly FakeLogger<ExecutorDeAcaoBot> _log = new();
        private readonly FluxoEntity _fluxo;

        public ExecutorDeAcaoBotCancelarPipelineX6Tests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha("0123456789abcdef0123456789abcdef01234567");

            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, Guid.NewGuid()));
            _uow.SaveChangesAsync().Returns(1);
            _gitlab.ApagarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
        }

        private static T Definir<T>(T e, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(e, id);
            return e;
        }

        private sealed class RelogioFixo : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(Agora);
        }

        private ConclusaoDaAcaoBot Conclusao(RegistrarProgressoDaAcao progresso)
            => new(_acoes, _aplicacoes, _projetos, _gitlab, progresso, _publicador,
                new FakeLogger<ConclusaoDaAcaoBot>(), _entregas, _uow, new RelogioFixo());

        private RegistrarProgressoDaAcao Progresso()
            => new(_acoes, Substitute.For<IAcessoAplicacaoQuery>(), _uow, Substitute.For<IAuditoria>(), Substitute.For<IDescarteDoPainel>(),
                new RelogioFixo(), Substitute.For<Esteira.Application.Eventos.IPublicadorDeEventos>());

        private ExecutorDeAcaoBot Executor()
        {
            var progresso = Progresso();
            var contexto = new ContextoGitLabDaAcao(_aplicacoes, _projetos, new FakeLogger<ContextoGitLabDaAcao>());
            return new ExecutorDeAcaoBot(_acoes, Substitute.For<IPessoaRepositorio>(), _gitlab, progresso, contexto, Conclusao(progresso),
                _uow, new RelogioFixo(), _log, _entregas);
        }

        private string Tag => $"fluxo/{_fluxo.PublicId}";

        private AcaoBotEntity Cancelamento(long projetoId = ProjetoId)
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(PipelineDaEtapa, Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, projetoId, FluxoId, TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 0, PessoaId, Agora.AddMinutes(-9)).Value, 1);
            acao.RegistrarPipeline(PipelineDaAcao);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            return acao;
        }

        private void MatarOFluxo(string como)
        {
            var morte = como == "superado"
                ? _fluxo.Superar(FluxoId + 1, Agora.AddMinutes(-6))
                : _fluxo.Cancelar(DestinoDoCodigo.Reverter, "o negócio não quer mais", "sub-pub", "Pub", Agora.AddMinutes(-6));
            morte.IsSuccess.Should().BeTrue();
        }

        private static Result<PipelineGitLabDto> Resposta(string tipo, long pipelineId) => tipo switch
        {
            "transitorio" => Result<PipelineGitLabDto>.Falha(new Erro("gitlab.indisponivel", "segredo", TipoErro.Failure)),
            "definitivo" => Result<PipelineGitLabDto>.Falha(new Erro("gitlab.sem-permissao", "segredo", TipoErro.Forbidden)),
            "inexistente" => Result<PipelineGitLabDto>.Falha(new Erro("gitlab.nao-cancelavel", "segredo", TipoErro.Conflict)),
            _ => Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(pipelineId, "canceled"))
        };

        private void Cancelar(string daAcao, string daEtapa)
        {
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, PipelineDaAcao, Arg.Any<CancellationToken>()).Returns(Resposta(daAcao, PipelineDaAcao));
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, PipelineDaEtapa, Arg.Any<CancellationToken>()).Returns(Resposta(daEtapa, PipelineDaEtapa));
        }

        [Theory, DisplayName("3: Fluxo Superado ou cancelado perde a tag mesmo com o cancelamento falhando (transitório, definitivo) ou a pipeline já inexistente")]
        [InlineData("superado", "transitorio", SituacaoDaExecucao.Transitoria)]
        [InlineData("cancelado", "transitorio", SituacaoDaExecucao.Transitoria)]
        [InlineData("superado", "definitivo", SituacaoDaExecucao.Falhou)]
        [InlineData("cancelado", "definitivo", SituacaoDaExecucao.Falhou)]
        [InlineData("superado", "inexistente", SituacaoDaExecucao.Concluida)]
        [InlineData("cancelado", "inexistente", SituacaoDaExecucao.Concluida)]
        public async Task FluxoNaoVivo_ApagaATag(string morte, string falha, SituacaoDaExecucao esperada)
        {
            MatarOFluxo(morte);
            var acao = Cancelamento();
            Cancelar(falha, "ok");

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(esperada);
            await _gitlab.Received(1).ApagarTagAsync(Grupo, ProjetoGitLabId, Tag, Arg.Any<CancellationToken>());
        }

        [Theory, DisplayName("3: a tag de Fluxo vivo nunca é apagada, com o cancelamento certo ou falhando")]
        [InlineData("ok")]
        [InlineData("transitorio")]
        [InlineData("definitivo")]
        [InlineData("inexistente")]
        public async Task FluxoVivo_PreservaATag(string resposta)
        {
            var acao = Cancelamento();
            Cancelar(resposta, "ok");

            await Executor().ExecutarAsync(acao.PublicId, Ct);

            await _gitlab.DidNotReceiveWithAnyArgs().ApagarTagAsync(default!, default, default!, default);
        }

        [Fact, DisplayName("3: tag que não apaga por erro transitório vence o definitivo do cancelamento (o retry tenta de novo)")]
        public async Task TagComErroTransitorio_NaoFalhaAAcao()
        {
            MatarOFluxo("superado");
            var acao = Cancelamento();
            Cancelar("definitivo", "ok");
            _gitlab.ApagarTagAsync(Grupo, ProjetoGitLabId, Tag, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Transitoria);
            acao.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Theory, DisplayName("4: quando o transitório vence, o definitivo vai para um Warning antes do retry, sem o texto do GitLab")]
        [InlineData("definitivo", "transitorio", PipelineDaAcao)]
        [InlineData("transitorio", "definitivo", PipelineDaEtapa)]
        public async Task TransitorioVence_RegistraODefinitivo(string daAcao, string daEtapa, long pipelineDoDefinitivo)
        {
            var acao = Cancelamento();
            Cancelar(daAcao, daEtapa);

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Transitoria);

            _log.Collector.GetSnapshot().Should().ContainSingle(l => l.Level == LogLevel.Warning)
                .Which.Message.Should().Contain("gitlab.sem-permissao").And.Contain(pipelineDoDefinitivo.ToString()).And.NotContain("segredo");
        }

        [Fact, DisplayName("5: violação de outro índice no pedido de cancelamento sobe como erro, sem descartar nada")]
        public async Task OutroIndice_Sobe()
        {
            var origem = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, PessoaId, Agora).Value, 2);
            _uow.SaveChangesAsync().Returns(Task.FromException<int>(new ViolacaoDeUnicidadeException("IX_Fluxo_ProjetoId_Versao")));

            await FluentActions.Awaiting(() => Conclusao(Progresso()).PedirCancelamentoDaPipelineAsync(origem, 111, Ct))
                .Should().ThrowAsync<ViolacaoDeUnicidadeException>();

            _uow.DidNotReceiveWithAnyArgs().Descartar();
        }

        [Fact, DisplayName("7: Projeto da Ação não resolvido falha com gitlab.projeto-nao-encontrado")]
        public async Task ProjetoNaoEncontrado_CodigoUnico()
        {
            var acao = Cancelamento(ProjetoId + 1);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.CodigoErro.Should().Be("gitlab.projeto-nao-encontrado");
            acao.CodigoErro.Should().Be("gitlab.projeto-nao-encontrado");
        }
    }
}
