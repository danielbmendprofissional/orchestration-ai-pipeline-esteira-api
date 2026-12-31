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
    // E4.3 (critérios 5, 6 e 7): o executor das Ações `promover` (hml e produção) e `disparar-fluxo` em produção (Atalho).
    // GitLab falso; RegistrarProgressoDaAcao e ConclusaoDaAcaoBot são os de verdade.
    [Trait("Fatia", "E4")]
    public class ExecutorDeAcaoBotPromoverE4Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5;
        private const long PessoaId = 9;
        private const long ProjetoId = 71;
        private const long ProjetoGitLabId = 7101;
        private const long FluxoId = 100;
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
        private readonly Guid _appPublicId = Guid.NewGuid();
        private readonly Guid _entregaPublicId = Guid.NewGuid();
        private readonly FluxoEntity _fluxo;
        private IReadOnlyDictionary<string, string>? _variaveis;
        private string? _refDaPipeline;

        public ExecutorDeAcaoBotPromoverE4Tests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(Sha);

            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(_appPublicId);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entregaPublicId));
            _uow.SaveChangesAsync().Returns(1);

            _gitlab.CriarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _gitlab.CriarTriggerTokenAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<TriggerTokenGitLabDto>.Sucesso(new TriggerTokenGitLabDto(55, "trg-NOVO")));
            _gitlab.ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(c =>
                {
                    _refDaPipeline = c.ArgAt<string>(3);
                    _variaveis = c.ArgAt<IReadOnlyDictionary<string, string>>(4);
                    return Result<long>.Sucesso(9001);
                });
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

        private AcaoBotEntity Acao(TipoAcaoBot tipo, AmbienteDeploy ambiente)
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, tipo, ambiente, 0, PessoaId, Agora.AddMinutes(-9)).Value, 1);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            return acao;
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

        private string Tag => $"fluxo/{_fluxo.PublicId}";

        [Theory, DisplayName("5/6: promover dispara a pipeline da tag do Fluxo com PIPELINE_PROCESS=promocao e ARTEFATO_SHA = SHA do Fluxo")]
        [InlineData(AmbienteDeploy.Hml, "hml")]
        [InlineData(AmbienteDeploy.Producao, "production")]
        public async Task PromoveComOContrato(AmbienteDeploy ambiente, string env)
        {
            var acao = Acao(TipoAcaoBot.Promover, ambiente);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _refDaPipeline.Should().Be(Tag);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "promocao",
                ["PIPELINE_TITULO"] = _variaveis!["PIPELINE_TITULO"],
                ["PIPELINE_ENV"] = env,
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["ARTEFATO_SHA"] = Sha,
            });
            _variaveis!["PIPELINE_TITULO"].Should().StartWith(ambiente == AmbienteDeploy.Hml ? "Promover para HML" : "Promover para produção");
            acao.PipelineId.Should().Be(9001);
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
        }

        [Theory, DisplayName("9: Fluxo com versão: a produção leva PIPELINE_VERSION (o rótulo sai na própria pipeline); o hml não")]
        [InlineData(AmbienteDeploy.Hml, null)]
        [InlineData(AmbienteDeploy.Producao, "1.4.0")]
        public async Task VersaoSoNaProducao(AmbienteDeploy ambiente, string? esperada)
        {
            _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.4.0").Value).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.Promover, ambiente);

            await Executor().ExecutarAsync(acao.PublicId, Ct);

            _variaveis!.GetValueOrDefault("PIPELINE_VERSION").Should().Be(esperada);
        }

        [Fact, DisplayName("5: reentrega do promover que já tem a pipeline confirma sem disparar de novo")]
        public async Task ReentregaDoPromover()
        {
            var acao = Acao(TipoAcaoBot.Promover, AmbienteDeploy.Hml);
            acao.Iniciar(Agora.AddMinutes(-5));
            acao.RegistrarPipeline(9001);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("5: falha do promover do hml leva a Etapa hml a falhou com acao-bot.falhou")]
        public async Task FalhaDoPromoverLevaAEtapaAFalhou()
        {
            var acao = Acao(TipoAcaoBot.Promover, AmbienteDeploy.Hml);
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.sem-permissao", "sem permissão", TipoErro.Forbidden)));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            var hml = _fluxo.Etapa(EtapaDoFluxo.Hml);
            hml.Estado.Should().Be(EstadoEtapa.Falhou);
            hml.CodigoFalha.Should().Be("acao-bot.falhou");
        }

        [Fact, DisplayName("5: falha do promover da produção já confirmada leva a prd a falhou, no mesmo SaveChanges da Ação")]
        public async Task FalhaDoPromoverDaProducaoLevaAPrdAFalhou()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "motivo", Agora.AddMinutes(-8));
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "motivo", Agora.AddMinutes(-8));
            _fluxo.AplicarAprovacao(Agora.AddMinutes(-7));
            var pessoa = PessoaEntity.Criar("sub-pub", "Pub", "p@x.com", Agora);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(pessoa, 99, false, null, Agora.AddMinutes(-6)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.Promover, AmbienteDeploy.Producao);
            _gitlab.CriarPipelinePorTriggerAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Falha(new Erro("gitlab.sem-permissao", "sem permissão", TipoErro.Forbidden)));
            var estadosNoSave = new List<EstadoEtapa>();
            _uow.SaveChangesAsync().Returns(_ => { estadosNoSave.Add(_fluxo.Etapa(EtapaDoFluxo.Prd).Estado); return 1; });

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(EstadoEtapa.Falhou);
            estadosNoSave.Last().Should().Be(EstadoEtapa.Falhou, "o save que grava a Ação Falhou já leva a Etapa");
        }

        [Fact, DisplayName("7: disparar-fluxo em produção (Atalho) cria a tag e dispara o fluxo em production com ATALHO_POR e ATALHO_MOTIVO")]
        public async Task DisparaFluxoEmProducaoComAtalho()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe da Silva", "incidente em produção", Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            _fluxo.Etapa(EtapaDoFluxo.Hml).Pular("Chefe da Silva", "incidente em produção", Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.DispararFluxo, AmbienteDeploy.Producao);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.Received(1).CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>());
            _refDaPipeline.Should().Be(Tag);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "fluxo",
                ["PIPELINE_TITULO"] = _variaveis!["PIPELINE_TITULO"],
                ["PIPELINE_ENV"] = "production",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["FLUXO_SHA"] = Sha,
                ["ATALHO_POR"] = "Chefe da Silva",
                ["ATALHO_MOTIVO"] = "incidente em produção",
            });
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }
    }
}
