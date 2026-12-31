using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas.Rollback;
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

namespace Esteira.Application.Tests.Fatias
{
    // E6.4 (critério 11): o executor da Ação `reverter`: pipeline por trigger com PIPELINE_PROCESS=rollback sobre o SHA alvo, reentrega sem segunda
    // pipeline, Ação seguinte da cadeia só depois da confirmação da anterior. A Ação segue `executando` até o webhook ver o fim da pipeline.
    [Trait("Fatia", "E6")]
    public class ExecutorDeAcaoBotReverterE6Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5, PessoaId = 9, ProjetoId = 71, ProjetoGitLabId = 7101, FluxoId = 100;
        private const string Grupo = "valuto";
        private const string ShaRevertido = "0123456789abcdef0123456789abcdef01234567";
        private const string ShaAlvo = "fedcba9876543210fedcba9876543210fedcba98";
        private const string Motivo = "a versão publicada quebrou o checkout";
        private static readonly DateTime Agora = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IRollbackRepositorio _rollbacks = Substitute.For<IRollbackRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IDescarteDoPainel _painel = Substitute.For<IDescarteDoPainel>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly Guid _entregaPublicId = Guid.NewGuid();
        private readonly FluxoEntity _fluxo;
        private readonly AcaoBotEntity _acao;
        private readonly RollbackDoProjetoEntity _rollback;
        private IReadOnlyDictionary<string, string>? _variaveis;
        private string? _ref;

        public ExecutorDeAcaoBotReverterE6Tests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(ShaRevertido);

            _rollback = Definir(RollbackDoProjetoEntity.Pedir(ProjetoId, 1, FluxoId, 50, ShaAlvo, Motivo, "sub-pub", "Pub", Agora.AddMinutes(-9)).Value, 600);
            _acao = Nova(null, 1);

            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entregaPublicId));
            _rollbacks.ObterAbertoDoProjetoAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_rollback);
            _uow.SaveChangesAsync().Returns(1);

            _gitlab.CriarTriggerTokenAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<TriggerTokenGitLabDto>.Sucesso(new TriggerTokenGitLabDto(55, "trg-NOVO")));
            _gitlab.ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(c =>
                {
                    _ref = c.ArgAt<string>(3);
                    _variaveis = c.ArgAt<IReadOnlyDictionary<string, string>>(4);
                    return Result<long>.Sucesso(9801);
                });
        }

        private AcaoBotEntity Nova(long? dependeDe, long id)
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1,
                PessoaId, Agora.AddMinutes(-9), Motivo, dependeDeAcaoId: dependeDe, shaAlvo: ShaAlvo).Value, id);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            return acao;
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

        private ExecutorDeAcaoBot Executor()
        {
            var relogio = new RelogioFixo();
            var progresso = new RegistrarProgressoDaAcao(_acoes, _acesso, _uow, _auditoria, _painel, relogio, Substitute.For<Esteira.Application.Eventos.IPublicadorDeEventos>());
            var contexto = new ContextoGitLabDaAcao(_aplicacoes, _projetos, new FakeLogger<ContextoGitLabDaAcao>());
            var conclusao = new ConclusaoDaAcaoBot(_acoes, _aplicacoes, _projetos, _gitlab, progresso, _publicador,
                new FakeLogger<ConclusaoDaAcaoBot>(), _entregas, _uow, relogio,
                new RollbackDeProducao(_rollbacks, Substitute.For<ILiberacaoRepositorio>(), _projetos, _acoes, _uow, _auditoria, _publicador, relogio));
            return new ExecutorDeAcaoBot(_acoes, _pessoas, _gitlab, progresso, contexto, conclusao, _uow, relogio,
                new FakeLogger<ExecutorDeAcaoBot>(), _entregas, _rollbacks);
        }

        private Task NenhumaPipelineCriada()
            => _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);

        [Fact, DisplayName("11: reverter cria a pipeline por trigger com PIPELINE_PROCESS=rollback, PIPELINE_ENV=production, ENTREGA_ID, FLUXO_ID, ROLLBACK_SHA e ROLLBACK_MOTIVO")]
        public async Task CriaAPipelineDoRollback()
        {
            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            _ref.Should().Be($"fluxo/{_fluxo.PublicId}");
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "rollback",
                ["PIPELINE_TITULO"] = "Voltar a produção à versão anterior",
                ["PIPELINE_ENV"] = "production",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["ROLLBACK_SHA"] = ShaAlvo,
                ["ROLLBACK_MOTIVO"] = Motivo,
            });
            _acao.PipelineId.Should().Be(9801);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando, "quem confirma é o fim da pipeline (webhook), não a criação dela");
            _rollback.Estado.Should().Be(EstadoDoRollback.Executando, "o consumer pegou a Ação: pedido -> executando");
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("11: reentrega da Ação que já tem pipeline não cria segunda pipeline")]
        public async Task ReentregaNaoCriaSegunda()
        {
            _acao.Iniciar(Agora).IsSuccess.Should().BeTrue();
            _acao.RegistrarPipeline(9801);

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            await NenhumaPipelineCriada();
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTriggerTokenAsync(default!, default, default!, default);
        }

        [Fact, DisplayName("11: reentrega de Ação já confirmada ou falhada não escreve nada no GitLab")]
        public async Task AcaoTerminalNaoRepete()
        {
            _acao.Iniciar(Agora).IsSuccess.Should().BeTrue();
            _acao.Confirmar(Agora).IsSuccess.Should().BeTrue();

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.JaConcluida);
            await NenhumaPipelineCriada();
        }

        [Fact, DisplayName("11: a Ação do rollback seguinte da cadeia espera a anterior confirmar: não cria pipeline e não sai de pedida")]
        public async Task SeguinteEsperaAAnterior()
        {
            var anterior = Definir(AcaoBotEntity.CriarDeFluxo(AppId, 70, 99, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1, PessoaId, Agora, Motivo, shaAlvo: ShaAlvo).Value, 400);
            _acoes.ObterAsync(400, Arg.Any<CancellationToken>()).Returns(anterior);
            var seguinte = Nova(400, 2);

            var r = await Executor().ExecutarAsync(seguinte.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoDependencia);
            seguinte.Estado.Should().Be(EstadoAcaoBot.Pedida);
            await NenhumaPipelineCriada();
        }

        [Fact, DisplayName("11: com a anterior confirmada, a Ação seguinte cria a pipeline")]
        public async Task SeguinteComAnteriorConfirmada()
        {
            var anterior = Definir(AcaoBotEntity.CriarDeFluxo(AppId, 70, 99, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1, PessoaId, Agora, Motivo, shaAlvo: ShaAlvo).Value, 400);
            anterior.Iniciar(Agora).IsSuccess.Should().BeTrue();
            anterior.Confirmar(Agora).IsSuccess.Should().BeTrue();
            _acoes.ObterAsync(400, Arg.Any<CancellationToken>()).Returns(anterior);
            var seguinte = Nova(400, 2);

            var r = await Executor().ExecutarAsync(seguinte.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            seguinte.PipelineId.Should().Be(9801);
        }

        [Fact, DisplayName("11: Ação sem SHA alvo falha com acao-bot.sem-sha-alvo, sem pipeline")]
        public async Task SemShaAlvo()
        {
            var sem = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 2, PessoaId, Agora, Motivo).Value, 3);
            _acoes.ObterPorPublicIdAsync(sem.PublicId, Arg.Any<CancellationToken>()).Returns(sem);

            var r = await Executor().ExecutarAsync(sem.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            r.CodigoErro.Should().Be("acao-bot.sem-sha-alvo");
            await NenhumaPipelineCriada();
        }

        [Theory, DisplayName("13: a Ação reverter que falha sem criar pipeline leva o RollbackDoProjeto a falhou na mesma falha (o Reexecutar passa a valer)")]
        [InlineData("gitlab.nao-encontrado", TipoErro.NotFound)]
        [InlineData("gitlab.proibido", TipoErro.Forbidden)]
        public async Task ErroDefinitivoSemPipelineFalhaORollback(string codigo, TipoErro tipo)
        {
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro(codigo, "x", tipo)));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            _acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _rollback.Estado.Should().Be(EstadoDoRollback.Falhou);
        }

        [Fact, DisplayName("13: sem SHA alvo a Ação reverter falha e o rollback também vai a falhou")]
        public async Task SemShaAlvoFalhaORollback()
        {
            var sem = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 2, PessoaId, Agora, Motivo).Value, 3);
            _acoes.ObterPorPublicIdAsync(sem.PublicId, Arg.Any<CancellationToken>()).Returns(sem);

            await Executor().ExecutarAsync(sem.PublicId, Ct);

            _rollback.Estado.Should().Be(EstadoDoRollback.Falhou);
        }

        [Fact, DisplayName("11: GitLab fora é transitório: a Ação segue executando para o retry e o token é apagado")]
        public async Task GitLabForaEhTransitorio()
        {
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Unavailable)));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Transitoria);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando);
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
        }
    }
}
