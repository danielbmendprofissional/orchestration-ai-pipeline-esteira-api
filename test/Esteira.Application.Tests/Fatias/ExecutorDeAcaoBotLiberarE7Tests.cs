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
using Microsoft.Extensions.Logging.Testing;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    // E7.3 (critério 9): o executor da Ação `liberar`: pipeline por trigger com PIPELINE_PROCESS=liberacao na tag do Fluxo, reentrega sem segunda
    // pipeline, Ação do Projeto dependente só depois da confirmação da anterior. A Ação segue `executando` até o webhook ver o fim da pipeline.
    [Trait("Fatia", "E7")]
    public class ExecutorDeAcaoBotLiberarE7Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5, PessoaId = 9, ProjetoId = 71, ProjetoGitLabId = 7101, FluxoId = 100;
        private const string Grupo = "valuto";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime Agora = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IDescarteDoPainel _painel = Substitute.For<IDescarteDoPainel>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly Guid _entregaPublicId = Guid.NewGuid();
        private readonly FluxoEntity _fluxo;
        private readonly AcaoBotEntity _acao;
        private IReadOnlyDictionary<string, string>? _variaveis;
        private string? _ref;

        public ExecutorDeAcaoBotLiberarE7Tests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(Sha);

            _acao = Nova("B2", null, 1);

            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entregaPublicId));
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
                    return Result<long>.Sucesso(9601);
                });
        }

        private AcaoBotEntity Nova(string lista, long? dependeDe, long id, TipoAcaoBot tipo = TipoAcaoBot.Liberar)
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, tipo, AmbienteDeploy.Producao, 0,
                PessoaId, Agora.AddMinutes(-9), lista, dependeDeAcaoId: dependeDe).Value, id);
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
                new FakeLogger<ConclusaoDaAcaoBot>(), _entregas, _uow, relogio);
            return new ExecutorDeAcaoBot(_acoes, _pessoas, _gitlab, progresso, contexto, conclusao, _uow, relogio,
                new FakeLogger<ExecutorDeAcaoBot>(), _entregas);
        }

        private Task NenhumaPipelineCriada()
            => _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);

        [Fact, DisplayName("9: liberar cria a pipeline por trigger na tag do Fluxo com PIPELINE_PROCESS=liberacao, PIPELINE_ENV=production, ENTREGA_ID, FLUXO_ID e ARTEFATO_SHA")]
        public async Task CriaAPipelineDaLiberacao()
        {
            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            _ref.Should().Be($"fluxo/{_fluxo.PublicId}");
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "liberacao",
                ["PIPELINE_TITULO"] = "Liberar em produção",
                ["PIPELINE_ENV"] = "production",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["ARTEFATO_SHA"] = Sha,
            });
            _acao.PipelineId.Should().Be(9601);
            _acao.Estado.Should().Be(EstadoAcaoBot.Executando, "quem confirma é o fim da pipeline (webhook), não a criação dela");
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("14: aplicar-flags (Desligar e Reaplicar) cria a pipeline com PIPELINE_PROCESS=flag e segue executando até o fim da pipeline")]
        public async Task AplicarFlagsCriaAPipelineFlag()
        {
            var acao = Nova("B2", null, 2, TipoAcaoBot.AplicarFlags);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            _ref.Should().Be($"fluxo/{_fluxo.PublicId}");
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "flag",
                ["PIPELINE_TITULO"] = "Aplicar flags em produção",
                ["PIPELINE_ENV"] = "production",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["ARTEFATO_SHA"] = Sha,
            });
            (acao.PipelineId, acao.Estado).Should().Be((9601L, EstadoAcaoBot.Executando));
        }

        [Fact, DisplayName("9: reentrega da Ação que já tem pipeline não cria segunda pipeline")]
        public async Task ReentregaNaoCriaSegunda()
        {
            _acao.Iniciar(Agora).IsSuccess.Should().BeTrue();
            _acao.RegistrarPipeline(9601);

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            await NenhumaPipelineCriada();
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTriggerTokenAsync(default!, default, default!, default);
        }

        [Fact, DisplayName("9: a Ação do Projeto dependente espera a anterior: não confirmada, não cria pipeline e não sai de pedida")]
        public async Task DependenteEsperaAAnterior()
        {
            var anterior = Definir(AcaoBotEntity.CriarDeFluxo(AppId, 70, 99, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, PessoaId, Agora, "B2").Value, 400);
            _acoes.ObterAsync(400, Arg.Any<CancellationToken>()).Returns(anterior);
            var dependente = Nova("B2", 400, 2);

            var r = await Executor().ExecutarAsync(dependente.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoDependencia);
            dependente.Estado.Should().Be(EstadoAcaoBot.Pedida);
            await NenhumaPipelineCriada();
        }

        [Fact, DisplayName("9: com a anterior confirmada, a Ação dependente cria a pipeline")]
        public async Task DependenteComAnteriorConfirmada()
        {
            var anterior = Definir(AcaoBotEntity.CriarDeFluxo(AppId, 70, 99, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, PessoaId, Agora, "B2").Value, 400);
            anterior.Iniciar(Agora).IsSuccess.Should().BeTrue();
            anterior.Confirmar(Agora).IsSuccess.Should().BeTrue();
            _acoes.ObterAsync(400, Arg.Any<CancellationToken>()).Returns(anterior);
            var dependente = Nova("B2", 400, 2);

            var r = await Executor().ExecutarAsync(dependente.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            dependente.PipelineId.Should().Be(9601);
        }

        [Fact, DisplayName("9: Fluxo sem SHA falha a Ação com acao-bot.fluxo-sem-sha, sem pipeline")]
        public async Task SemSha()
        {
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>())
                .Returns(new FluxoParaDisparo(Definir(EntregaEntity.Abrir(
                        Definir(AplicacaoEntity.Criar("V", "VAL", 10, Grupo).Value, AppId),
                        Definir(PessoaEntity.Criar("s", "A", "a@x.com", Agora), PessoaId),
                        [new FluxoDaEntrega(Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId), true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])],
                        Agora).Value.Fluxos[0], FluxoId), _entregaPublicId));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            r.CodigoErro.Should().Be("acao-bot.fluxo-sem-sha");
            await NenhumaPipelineCriada();
        }

        [Fact, DisplayName("9: GitLab fora é transitório: a Ação segue executando para o retry e o token é apagado")]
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
