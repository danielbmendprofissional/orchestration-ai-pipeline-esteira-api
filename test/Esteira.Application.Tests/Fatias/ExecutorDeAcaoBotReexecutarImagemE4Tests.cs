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
    // E4.8 (critério 27): o executor do `reexecutar` segue a escolha gravada na Ação: reaproveitar-imagem dispara `promocao` (ARTEFATO_SHA, sem tag nova),
    // reconstruir-imagem dispara `fluxo` (tag idempotente + FLUXO_SHA), em qualquer Ambiente.
    [Trait("Fatia", "E4")]
    public class ExecutorDeAcaoBotReexecutarImagemE4Tests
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
        private IReadOnlyDictionary<string, string>? _variaveis;

        public ExecutorDeAcaoBotReexecutarImagemE4Tests()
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
            _pessoas.ObterPorIdAsync(PessoaId, Arg.Any<CancellationToken>()).Returns(pessoa);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(Guid.NewGuid());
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

        private AcaoBotEntity Reexecutar(AmbienteDeploy ambiente, string escolha)
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Reexecutar, ambiente, 1, PessoaId, Agora.AddMinutes(-9), escolha).Value, 1);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            return acao;
        }

        [Theory, DisplayName("27: reexecutar com reaproveitar-imagem dispara promocao com ARTEFATO_SHA, inclusive no qa, sem criar tag")]
        [InlineData(AmbienteDeploy.Qa, "qa")]
        [InlineData(AmbienteDeploy.Hml, "hml")]
        [InlineData(AmbienteDeploy.Producao, "production")]
        public async Task Reaproveita(AmbienteDeploy ambiente, string env)
        {
            var acao = Reexecutar(ambiente, "reaproveitar-imagem");

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "promocao",
                ["PIPELINE_ENV"] = env,
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["ARTEFATO_SHA"] = Sha,
            });
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
        }

        [Theory, DisplayName("27: reexecutar com reconstruir-imagem dispara o fluxo (FLUXO_SHA, tag idempotente) também no hml e na produção")]
        [InlineData(AmbienteDeploy.Qa, "qa")]
        [InlineData(AmbienteDeploy.Hml, "hml")]
        [InlineData(AmbienteDeploy.Producao, "production")]
        public async Task Reconstroi(AmbienteDeploy ambiente, string env)
        {
            var acao = Reexecutar(ambiente, "reconstruir-imagem");

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _variaveis.Should().ContainKey("FLUXO_SHA").And.NotContainKey("ARTEFATO_SHA");
            _variaveis!["PIPELINE_PROCESS"].Should().Be("fluxo");
            _variaveis["PIPELINE_ENV"].Should().Be(env);
            await _gitlab.Received(1).CriarTagAsync(Grupo, ProjetoGitLabId, $"fluxo/{_fluxo.PublicId}", Sha, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("E4 review r9: disparar-fluxo do qa com a Etapa qa pulada (Atalho) não cria tag nem pipeline; a Ação confirma")]
        public async Task DispararNoQaComQaPulado_NaoDispara()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente", Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, PessoaId, Agora.AddMinutes(-9)).Value, 3);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _variaveis.Should().BeNull();
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("E4 review r9 (corrida): o Atalho pula o qa depois de o executor ler o Fluxo e antes da pipeline sair: a releitura no banco impede o disparo")]
        public async Task DispararNoQa_AtalhoGravadoDepoisDaLeitura_NaoCriaPipeline()
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, PessoaId, Agora.AddMinutes(-9)).Value, 4);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);   // o Fluxo em memória ainda mostra o qa não pulado

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
            await _gitlab.Received().ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());   // o token criado é apagado
        }

        [Fact, DisplayName("E4 review r10 (corrida): o Atalho pula o qa entre a criação da pipeline e o registro do PipelineId: o executor relê e pede cancelar-pipeline dessa pipeline")]
        public async Task DispararNoQa_AtalhoNaJanelaDoRegistro_CancelaAPipelineCriada()
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 0, PessoaId, Agora.AddMinutes(-9)).Value, 5);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            var pedidas = new List<AcaoBotEntity>();
            await _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => pedidas.Add(a)), Arg.Any<CancellationToken>());
            // 1ª leitura (antes de criar a pipeline): ainda não pulado. 2ª (depois do registro): o Atalho já gravou.
            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(false, true);

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            acao.PipelineId.Should().Be(9001);
            var cancelar = pedidas.Should().ContainSingle().Subject;
            (cancelar.Tipo, cancelar.Ambiente, cancelar.FluxoId, cancelar.PipelineId).Should().Be((TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, (long?)FluxoId, (long?)9001));
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == cancelar.PublicId && m.Tipo == "cancelar-pipeline"), Arg.Any<CancellationToken>());
        }
    }
}
