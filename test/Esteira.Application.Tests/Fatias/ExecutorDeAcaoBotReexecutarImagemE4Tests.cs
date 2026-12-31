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
    [Trait("Fatia", "X6")]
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
        private readonly FakeLogger<ExecutorDeAcaoBot> _logExecutor = new();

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
                _logExecutor, _entregas);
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
                ["PIPELINE_TITULO"] = _variaveis!["PIPELINE_TITULO"],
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

        private AcaoBotEntity Acao(TipoAcaoBot tipo, AmbienteDeploy ambiente, long id, string? escolha = null)
        {
            var acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, tipo, ambiente, tipo == TipoAcaoBot.Reexecutar ? 1 : 0, PessoaId, Agora.AddMinutes(-9), escolha).Value, id);
            _acoes.ObterPorPublicIdAsync(acao.PublicId, Arg.Any<CancellationToken>()).Returns(acao);
            return acao;
        }

        private List<AcaoBotEntity> Capturar()
        {
            var lista = new List<AcaoBotEntity>();
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => lista.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            return lista;
        }

        [Fact, DisplayName("E4 review r11: reexecutar do qa com a Etapa qa pulada não cria tag nem pipeline (mesma proteção do disparar-fluxo)")]
        public async Task ReexecutarNoQaComQaPulado_NaoDispara()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente", Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.Reexecutar, AmbienteDeploy.Qa, 6, "reconstruir-imagem");

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("E4 review r11: reexecutar do qa: Atalho gravado entre a releitura e o registro do PipelineId cancela a pipeline criada; releitura antes de criar impede o disparo")]
        public async Task ReexecutarNoQa_Corridas()
        {
            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);
            var antes = Acao(TipoAcaoBot.Reexecutar, AmbienteDeploy.Qa, 7, "reconstruir-imagem");

            (await Executor().ExecutarAsync(antes.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);

            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(false, true);
            var pedidas = Capturar();
            var janela = Acao(TipoAcaoBot.Reexecutar, AmbienteDeploy.Qa, 8, "reconstruir-imagem");

            (await Executor().ExecutarAsync(janela.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            janela.PipelineId.Should().Be(9001);
            pedidas.Should().ContainSingle().Which.Should().Match<AcaoBotEntity>(a => a.Tipo == TipoAcaoBot.CancelarPipeline && a.PipelineId == 9001);
        }

        [Fact, DisplayName("E4 review r11: a proteção do qa não vale para hml (reexecutar/promover): qa pulada no banco não impede o deploy do hml")]
        public async Task ProtecaoSoDoQa()
        {
            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);
            var acao = Acao(TipoAcaoBot.Promover, AmbienteDeploy.Hml, 9);

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            acao.PipelineId.Should().Be(9001);
        }

        [Fact, DisplayName("E4 review r11: retomada (Ação do qa já com PipelineId) relê o qa pulado e pede o cancelamento, mesmo havendo um cancelar-pipeline anterior do mesmo ambiente com outra pipeline")]
        public async Task Retomada_CancelaOrfa_ComChaveQueNaoColide()
        {
            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);
            var pedidas = Capturar();
            var anterior = AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 0, PessoaId, Agora.AddMinutes(-20)).Value;
            anterior.RegistrarPipeline(5555);
            _acoes.ObterPorChaveAsync(anterior.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(anterior);
            var acao = Acao(TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 10);
            acao.RegistrarPipeline(9001);

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            var cancelar = pedidas.Should().ContainSingle().Subject;
            (cancelar.Tipo, cancelar.PipelineId).Should().Be((TipoAcaoBot.CancelarPipeline, (long?)9001));
            cancelar.ChaveIdempotencia.Should().NotBe(anterior.ChaveIdempotencia);
        }

        [Fact, DisplayName("E4 review r11: retomada com o qa não pulado só confirma, sem pedir cancelamento")]
        public async Task Retomada_SemAtalho_SoConfirma()
        {
            var pedidas = Capturar();
            var acao = Acao(TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 11);
            acao.RegistrarPipeline(9001);

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            pedidas.Should().BeEmpty();
        }

        [Fact, DisplayName("E4 review r11: cancelar-pipeline prioriza o PipelineId da Ação e também cancela a pipeline da Etapa quando for outra (melhor esforço)")]
        public async Task Cancelar_PriorizaAAcao_ECancelaAsDuas()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(4711, Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 12);
            acao.RegistrarPipeline(7001);
            var ordem = new List<long>();
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(c => { ordem.Add(c.ArgAt<long>(2)); return Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(c.ArgAt<long>(2), "canceled")); });

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            ordem.Should().Equal(7001, 4711);
        }

        [Fact, DisplayName("E4 review r12: a falha ao cancelar a pipeline velha da Etapa (melhor esforço) não derruba a Ação, mas vai para o log como Warning, sem texto do GitLab")]
        public async Task Cancelar_PipelineDaEtapaTerminal_FalhaEngolidaELogada()
        {
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(4711, Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 13);
            acao.RegistrarPipeline(7001);
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, 7001, Arg.Any<CancellationToken>())
                .Returns(Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(7001, "canceled")));
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, 4711, Arg.Any<CancellationToken>())
                .Returns(Result<PipelineGitLabDto>.Falha(new Erro("gitlab.nao-cancelavel", "segredo-do-gitlab", TipoErro.Conflict)));

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            var registro = _logExecutor.Collector.GetSnapshot().Should().ContainSingle(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning).Subject;
            registro.Message.Should().Contain("4711").And.Contain("já terminal").And.NotContain("segredo-do-gitlab");
        }

        private static Result<PipelineGitLabDto> SemPermissao() => Result<PipelineGitLabDto>.Falha(new Erro("gitlab.sem-permissao", "segredo", TipoErro.Forbidden));

        [Theory, DisplayName("E4 review r14: gitlab.sem-permissao em qualquer das duas pipelines FALHA a Ação, mas só depois de tentar a outra; a tag do Fluxo Superado cai (X6)")]
        [InlineData(7001)]
        [InlineData(4711)]
        public async Task Cancelar_SemPermissao_FalhaAAcaoDepoisDeTentarAOutra(long quemFalha)
        {
            var acao = CancelarComDuasPipelines(id => id == quemFalha ? SemPermissao() : Ok(id));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 7001, Arg.Any<CancellationToken>());
            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 4711, Arg.Any<CancellationToken>());
            await _gitlab.Received(1).ApagarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>());
            acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
        }

        [Fact, DisplayName("E4 review r15: sem-permissão numa e transitório na outra: o transitório vence (retry tenta as duas de novo; a Ação não falha)")]
        public async Task Cancelar_SemPermissaoETransitoria_TransitorioVence()
        {
            var acao = CancelarComDuasPipelines(id => id == 7001 ? SemPermissao() : Fora());

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Transitoria);
            acao.Estado.Should().Be(EstadoAcaoBot.Executando);
            await _gitlab.Received(1).ApagarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        private AcaoBotEntity CancelarComDuasPipelines(Func<long, Result<PipelineGitLabDto>> gitlab)
        {
            _fluxo.Superar(FluxoId + 1, Agora.AddMinutes(-6)).IsSuccess.Should().BeTrue();   // a tag só cai para Fluxo Superado
            _fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(4711, Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa, 14);
            acao.RegistrarPipeline(7001);
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(c => gitlab(c.ArgAt<long>(2)));
            _gitlab.ApagarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            return acao;
        }

        private static Result<PipelineGitLabDto> Ok(long id) => Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(id, "canceled"));
        private static Result<PipelineGitLabDto> Terminal() => Result<PipelineGitLabDto>.Falha(new Erro("gitlab.nao-cancelavel", "segredo", TipoErro.Conflict));
        private static Result<PipelineGitLabDto> Fora() => Result<PipelineGitLabDto>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure));

        [Fact, DisplayName("E4 review r13: Ação=P1 terminal (4xx) e Etapa=P2 viva: P2 é cancelada, a falha da P1 vira Warning, a tag cai e a Ação confirma")]
        public async Task Cancelar_PrimariaTerminal_SecundariaViva()
        {
            var acao = CancelarComDuasPipelines(id => id == 7001 ? Terminal() : Ok(id));

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 4711, Arg.Any<CancellationToken>());
            await _gitlab.Received(1).ApagarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>());
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            _logExecutor.Collector.GetSnapshot().Should().ContainSingle(l => l.Level == Microsoft.Extensions.Logging.LogLevel.Warning)
                .Which.Message.Should().Contain("7001").And.NotContain("segredo");
        }

        [Theory, DisplayName("E4 review r13: falha transitória em qualquer das duas pipelines vai para o retry do consumer DEPOIS de tentar a outra; a tag do Fluxo Superado cai (X6) e a Ação não confirma")]
        [InlineData(7001)]
        [InlineData(4711)]
        public async Task Cancelar_Transitoria_TentaAOutraEPropaga(long quemFalha)
        {
            var acao = CancelarComDuasPipelines(id => id == quemFalha ? Fora() : Ok(id));

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Transitoria);

            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 7001, Arg.Any<CancellationToken>());
            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 4711, Arg.Any<CancellationToken>());
            await _gitlab.Received(1).ApagarTagAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>());
            acao.Estado.Should().Be(EstadoAcaoBot.Executando);
        }

        [Fact, DisplayName("E4 review r13: as duas pipelines canceladas: tag cai e a Ação confirma")]
        public async Task Cancelar_AsDuasOk()
        {
            var acao = CancelarComDuasPipelines(Ok);

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 7001, Arg.Any<CancellationToken>());
            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 4711, Arg.Any<CancellationToken>());
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("E4 review r13: cancelamento órfão que perde a corrida da chave (ViolacaoDeUnicidade) conta como já pedido: não propaga, descarta o rastreio e a Ação confirma")]
        public async Task Retomada_CorridaDaChaveDoCancelamento_NaoBloqueiaAConfirmacao()
        {
            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);
            var acao = Acao(TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 15);
            acao.RegistrarPipeline(9001);
            // 1º save: o executando da Ação; 2º: o cancelamento órfão (perde a corrida da chave); depois, a confirmação.
            _uow.SaveChangesAsync().Returns(Task.FromResult(1), Task.FromException<int>(new ViolacaoDeUnicidadeException("IX_AcaoBot_ChaveIdempotencia")), Task.FromResult(1));

            (await Executor().ExecutarAsync(acao.PublicId, Ct)).Situacao.Should().Be(SituacaoDaExecucao.Concluida);

            _uow.Received().Descartar(Arg.Is<object[]>(e => e.Length == 1 && e[0] is AcaoBotEntity && ((AcaoBotEntity)e[0]).Tipo == TipoAcaoBot.CancelarPipeline));
            _uow.DidNotReceive().DescartarRastreamento();
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("E4 review r15: ConcorrenciaOtimista no cancelamento órfão não é engolida: propaga (o consumer reentrega) e nada é descartado")]
        public async Task Retomada_ConcorrenciaNoCancelamento_Propaga()
        {
            _entregas.QaPuladoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);
            var acao = Acao(TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 16);
            acao.RegistrarPipeline(9001);
            _uow.SaveChangesAsync().Returns(Task.FromResult(1), Task.FromException<int>(new ConcorrenciaOtimistaException(new Exception("xmin"))), Task.FromResult(1));

            await FluentActions.Awaiting(() => Executor().ExecutarAsync(acao.PublicId, Ct)).Should().ThrowAsync<ConcorrenciaOtimistaException>();

            _uow.DidNotReceiveWithAnyArgs().Descartar();
        }
    }
}
