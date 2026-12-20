using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.4 (critérios 13 e 15): o fim da pipeline `rollback` (success/failed), a Reexecução e o encerramento da trava "em rollback" quando a correção
    // conclui a produção. IRollbackDeProducao com repositórios e portas falsas.
    [Trait("Fatia", "E6")]
    public class RollbackFimEReexecucaoE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ApiId = 10, WebId = 11;
        private const string Motivo = "a versão publicada quebrou o checkout";
        private static readonly string ShaAlvo = new('a', 40);
        private static readonly ContextoDoRollback Publicador = new(AppId, PessoaId, "sub-pub", "Publicadora", false);

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0.AddHours(2), TimeSpan.Zero);
        }

        private readonly IRollbackRepositorio _rollbacks = Substitute.For<IRollbackRepositorio>();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAuditoria _auditoria = Substitute.For<IAuditoria>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly List<AcaoBotEntity> _adicionadas = [];
        private readonly ProjetoEntity _api = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ApiId);
        private readonly ProjetoEntity _web = Id(ProjetoEntity.Criar(AppId, 102, "grupo/web", "web", Stack.Angular), WebId);
        private readonly AplicacaoEntity _aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
        private readonly PessoaEntity _pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
        private readonly FluxoEntity _fluxoApi;
        private readonly FluxoEntity _fluxoWeb;
        private readonly RollbackDoProjetoEntity _rollbackApi;
        private readonly RollbackDoProjetoEntity _rollbackWeb;
        private readonly FlagDoAmbienteEntity _flagApi;
        private readonly FlagDoAmbienteEntity _flagWeb;
        private readonly AcaoBotEntity _acaoApi;
        private readonly AcaoBotEntity _acaoWeb;

        public RollbackFimEReexecucaoE6Tests()
        {
            var entrega = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
            [
                new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]),
                new FluxoDaEntrega(_web, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])
            ], T0).Value, 1030);
            _fluxoApi = Id(entrega.Fluxos[0], 30);
            _fluxoWeb = Id(entrega.Fluxos[1], 31);
            _fluxoApi.RegistrarSha(new string('c', 40));
            _fluxoWeb.RegistrarSha(new string('d', 40));

            // Cadeia de "voltar a Entrega": o front (web) primeiro, a API depois; a Ação da API espera a do web.
            _rollbackWeb = Id(RollbackDoProjetoEntity.Pedir(WebId, 1030, 31, 21, new string('e', 40), Motivo, "sub-pub", "Publicadora", T0).Value, 501);
            _rollbackApi = Id(RollbackDoProjetoEntity.Pedir(ApiId, 1030, 30, 20, ShaAlvo, Motivo, "sub-pub", "Publicadora", T0).Value, 500);
            _rollbackWeb.LigarProximoDaCadeia(500);
            _fluxoWeb.RegistrarReversao(501, T0);
            _fluxoApi.RegistrarReversao(500, T0);

            _acaoWeb = Id(AcaoBotEntity.CriarDeFluxo(AppId, WebId, 31, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1, PessoaId, T0, Motivo, shaAlvo: new string('e', 40)).Value, 901);
            _acaoApi = Id(AcaoBotEntity.CriarDeFluxo(AppId, ApiId, 30, TipoAcaoBot.Reverter, AmbienteDeploy.Producao, 1, PessoaId, T0, Motivo,
                dependeDeAcaoId: 901, shaAlvo: ShaAlvo).Value, 900);

            _flagApi = FlagDesligadaPeloRollback(ApiId);
            _flagWeb = FlagDesligadaPeloRollback(WebId);

            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<IReadOnlyList<ProjetoEntity>>([_api, _web]));
            _rollbacks.ObterAbertoDoProjetoAsync(ApiId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<RollbackDoProjetoEntity?>(_rollbackApi.Aberto ? _rollbackApi : null));
            _rollbacks.ObterAbertoDoProjetoAsync(WebId, Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult<RollbackDoProjetoEntity?>(_rollbackWeb.Aberto ? _rollbackWeb : null));
            _rollbacks.ListarFluxosDoProjetoAsync(ApiId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<FluxoEntity>>([_fluxoApi]));
            _rollbacks.ListarFluxosDoProjetoAsync(WebId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<FluxoEntity>>([_fluxoWeb]));
            _liberacoes.ObterFlagAsync(ApiId, "B2", Arg.Any<CancellationToken>()).Returns(_flagApi);
            _liberacoes.ObterFlagAsync(WebId, "B2", Arg.Any<CancellationToken>()).Returns(_flagWeb);
            _acoes.ListarDependentesAsync(901, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AcaoBotEntity>>([_acaoApi]));
            _acoes.ListarDependentesAsync(900, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<AcaoBotEntity>>([]));
            _acoes.AdicionarAsync(Arg.Do<AcaoBotEntity>(a => _adicionadas.Add(a)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private static FlagDoAmbienteEntity FlagDesligadaPeloRollback(long projetoId)
        {
            var f = FlagDoAmbienteEntity.Criar(projetoId, "B2", true, "sub-lib", T0);
            f.MarcarAplicado(T0);
            f.DesligarPorRollback("sub-pub", T0);
            return f;
        }

        private RollbackDeProducao Servico() => new(_rollbacks, _liberacoes, _projetos, _acoes, _uow, _auditoria, _publicador, new Relogio());

        // O consumer já pegou a Ação e criou a pipeline: Ação e rollback `executando`.
        private void EmExecucao(AcaoBotEntity acao, RollbackDoProjetoEntity rollback)
        {
            acao.Iniciar(T0).IsSuccess.Should().BeTrue();
            acao.RegistrarPipeline(9801);
            rollback.Iniciar(T0).IsSuccess.Should().BeTrue();
        }

        // ---- Fim da pipeline (critério 13) ----

        [Fact, DisplayName("13: success: Rollback concluido, flag aplicado (desligado), a Ação seguinte da cadeia é pedida ao consumer e uma LerFlags é pedida")]
        public async Task Success()
        {
            EmExecucao(_acaoWeb, _rollbackWeb);

            var r = await Servico().AoFimDaPipelineAsync(_acaoWeb, true, Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackWeb.Estado, _rollbackWeb.ConcluidoEm).Should().Be((EstadoDoRollback.Concluido, T0.AddHours(2)));
            (_flagWeb.Estado, _flagWeb.Ligado).Should().Be((EstadoDoFlag.Aplicado, false));
            _rollbackWeb.Aberto.Should().BeTrue("a trava só termina quando a correção publica");
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == _acaoApi.PublicId && m.Tipo == "reverter"), Arg.Any<CancellationToken>());
            var leitura = _adicionadas.Should().ContainSingle(a => a.Tipo == TipoAcaoBot.LerFlags).Subject;
            (leitura.ProjetoId, leitura.FluxoId).Should().Be((WebId, 21L), "a leitura usa o Fluxo alvo (prd concluída), não o revertido");
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == leitura.PublicId && m.Tipo == "ler-flags"), Arg.Any<CancellationToken>());
            _auditoria.Received().Registrar("Fluxo", _fluxoWeb.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.AplicacaoId == AppId && d.Origem == OrigemAuditoria.Pipeline));
        }

        [Fact, DisplayName("13: success de rollback já concluído (reentrega do webhook) não repete nada")]
        public async Task SuccessIdempotente()
        {
            EmExecucao(_acaoWeb, _rollbackWeb);
            (await Servico().AoFimDaPipelineAsync(_acaoWeb, true, Ct)).IsSuccess.Should().BeTrue();
            _publicador.ClearReceivedCalls();
            _adicionadas.Clear();

            var r = await Servico().AoFimDaPipelineAsync(_acaoWeb, true, Ct);

            r.IsSuccess.Should().BeTrue();
            _rollbackWeb.Estado.Should().Be(EstadoDoRollback.Concluido);
            _publicador.ReceivedCalls().Should().BeEmpty();
            _adicionadas.Should().BeEmpty();
        }

        [Fact, DisplayName("13: failed e canceled: Rollback falhou, o Projeto continua em rollback, flag falhou sem restaurar, a cadeia para (Ação seguinte cancelada e o rollback dela falhou)")]
        public async Task Falha()
        {
            EmExecucao(_acaoWeb, _rollbackWeb);

            var r = await Servico().AoFimDaPipelineAsync(_acaoWeb, false, Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackWeb.Estado, _rollbackWeb.Aberto).Should().Be((EstadoDoRollback.Falhou, true));
            (_flagWeb.Estado, _flagWeb.Ligado).Should().Be((EstadoDoFlag.Falhou, false), "nada é restaurado sozinho");
            _fluxoWeb.Revertido.Should().BeTrue();
            _acaoApi.Estado.Should().Be(EstadoAcaoBot.Cancelada);
            (_rollbackApi.Estado, _rollbackApi.Aberto).Should().Be((EstadoDoRollback.Falhou, true));
            (_flagApi.Estado, _flagApi.Ligado).Should().Be((EstadoDoFlag.Falhou, false));
            _adicionadas.Should().BeEmpty("sem LerFlags depois de falha");
            await _publicador.DidNotReceiveWithAnyArgs().Publish(Arg.Any<AcaoBotPedida>(), Arg.Any<CancellationToken>());
            _auditoria.Received().Registrar("Fluxo", _fluxoWeb.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(), Arg.Any<DadosDoRegistro>());
        }

        [Fact, DisplayName("13: Ação que não é `reverter` (ou sem rollback aberto do Fluxo) é ignorada, sem gravar")]
        public async Task IgnoraOutrasAcoes()
        {
            var liberar = Id(AcaoBotEntity.CriarDeFluxo(AppId, WebId, 31, TipoAcaoBot.Liberar, AmbienteDeploy.Producao, 0, PessoaId, T0, "B2").Value, 950);
            EmExecucao(_acaoWeb, _rollbackWeb);

            (await Servico().AoFimDaPipelineAsync(liberar, true, Ct)).IsSuccess.Should().BeTrue();

            _rollbackWeb.Estado.Should().Be(EstadoDoRollback.Executando);
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
        }

        // ---- Reexecutar (critério 13) ----

        private void WebFalhou()
        {
            EmExecucao(_acaoWeb, _rollbackWeb);
            _acaoWeb.Falhar("rollback.pipeline-falhou", T0).IsSuccess.Should().BeTrue();
            _rollbackWeb.Falhar(T0).IsSuccess.Should().BeTrue();
            _flagWeb.MarcarFalhou(T0).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("13: Reexecutar rollback falhou: tentativa + 1, nova Ação reverter com chave nova, ShaAlvo e motivo, pedida ao consumer; flag volta a aplicando; auditado")]
        public async Task Reexecuta()
        {
            WebFalhou();

            var r = await Servico().ReexecutarAsync(Publicador, _fluxoWeb, Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackWeb.Estado, _rollbackWeb.Tentativa).Should().Be((EstadoDoRollback.Pedido, 2));
            var nova = _adicionadas.Should().ContainSingle().Subject;
            (nova.Tipo, nova.Estado, nova.ShaAlvo, nova.Comentario, nova.FluxoId, nova.ProjetoId, nova.ChaveIdempotencia, nova.DependeDeAcaoId)
                .Should().Be((TipoAcaoBot.Reverter, EstadoAcaoBot.Pedida, new string('e', 40), Motivo, 31L, WebId, "7:31:reverter:producao:2", (long?)null));
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.AcaoId == nova.PublicId && m.Tipo == "reverter"), Arg.Any<CancellationToken>());
            (_flagWeb.Estado, _flagWeb.Ligado).Should().Be((EstadoDoFlag.Aplicando, false));
            _auditoria.Received().Registrar("Fluxo", _fluxoWeb.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.UsuarioNome == "Publicadora" && d.AplicacaoId == AppId));
        }

        [Fact, DisplayName("13: Reexecutar de rollback que não falhou (pedido, executando ou concluido): 409 rollback.reexecucao-invalida, nada gravado")]
        public async Task ReexecutarSoFalhou()
        {
            EmExecucao(_acaoWeb, _rollbackWeb);

            var r = await Servico().ReexecutarAsync(Publicador, _fluxoWeb, Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.reexecucao-invalida", TipoErro.Conflict));
            (_rollbackWeb.Estado, _rollbackWeb.Tentativa).Should().Be((EstadoDoRollback.Executando, 1));
            _adicionadas.Should().BeEmpty();
            _publicador.ReceivedCalls().Should().BeEmpty();
        }

        [Fact, DisplayName("13: Reexecutar de Fluxo sem rollback aberto (ou de outro Fluxo do Projeto): 409 rollback.reexecucao-invalida")]
        public async Task ReexecutarSemRollback()
        {
            var outro = Id(EntregaEntity.Abrir(_aplicacao, _pessoa,
                [new FluxoDaEntrega(_api, true, TipoMudanca.Minor, [new FatiaDaEntrega("C1", true)])], T0).Value.Fluxos[0], 77);

            var r = await Servico().ReexecutarAsync(Publicador, outro, Ct);

            r.Errors[0].Code.Should().Be("rollback.reexecucao-invalida");
            _adicionadas.Should().BeEmpty();
        }

        [Fact, DisplayName("13: rollback seguinte da cadeia que ficou falhou (a anterior falhou) também pode ser reexecutado, sem depender da Ação anterior")]
        public async Task ReexecutaOSeguinteDaCadeia()
        {
            EmExecucao(_acaoWeb, _rollbackWeb);
            (await Servico().AoFimDaPipelineAsync(_acaoWeb, false, Ct)).IsSuccess.Should().BeTrue();

            var r = await Servico().ReexecutarAsync(Publicador, _fluxoApi, Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackApi.Estado, _rollbackApi.Tentativa).Should().Be((EstadoDoRollback.Pedido, 2));
            var nova = _adicionadas.Should().ContainSingle().Subject;
            (nova.FluxoId, nova.ChaveIdempotencia, nova.DependeDeAcaoId).Should().Be((30L, "7:30:reverter:producao:2", (long?)null));
        }

        // ---- Encerramento da trava (critério 15) ----

        private static FluxoEntity Correcao(long id, ProjetoEntity projeto, AplicacaoEntity aplicacao, PessoaEntity pessoa)
            => Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("C9", false)])], T0).Value.Fluxos[0], id);

        private static ContextoDaOrquestracao Contexto => new(AppId, PessoaId, OrigemAuditoria.Pipeline);

        private void ApiConcluido()
        {
            EmExecucao(_acaoApi, _rollbackApi);
            _rollbackApi.Concluir(T0.AddMinutes(30)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("15: Fluxo posterior ao rollback concluido conclui a prd: grava EncerradoEm e EncerradoPorFluxoId, libera o Projeto e audita")]
        public async Task EncerraComACorrecao()
        {
            ApiConcluido();
            var correcao = Correcao(40, _api, _aplicacao, _pessoa);

            var r = await Servico().AoConcluirCorrecaoAsync(Contexto, correcao, Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackApi.EncerradoEm, _rollbackApi.EncerradoPorFluxoId, _rollbackApi.Aberto).Should().Be((T0.AddHours(2), (long?)40, false));
            _auditoria.Received().Registrar("Fluxo", correcao.PublicId, AcaoAuditoria.Alterou, Arg.Any<object?>(), Arg.Any<object?>(),
                Arg.Is<DadosDoRegistro>(d => d.AplicacaoId == AppId && d.Origem == OrigemAuditoria.Pipeline));
        }

        private static void PrdConcluida(FluxoEntity fluxo, int minutos)
        {
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1000 + fluxo.Id, T0.AddMinutes(minutos - 1));
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(minutos));
        }

        [Fact, DisplayName("15: Fluxo de Id menor MAS publicado depois do revertido (a ordem é a de publicação, não a do Id) encerra a trava")]
        public async Task FluxoDeIdMenorEncerra()
        {
            ApiConcluido();
            PrdConcluida(_fluxoApi, 10);
            var posterior = Correcao(20, _api, _aplicacao, _pessoa);
            PrdConcluida(posterior, 20);

            var r = await Servico().AoConcluirCorrecaoAsync(Contexto, posterior, Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackApi.Aberto, _rollbackApi.EncerradoPorFluxoId).Should().Be((false, (long?)20));
        }

        [Fact, DisplayName("15: o Fluxo ALVO (publicado antes do revertido) concluindo a prd de novo (reaplicar rótulo, reconciliador) NÃO encerra a trava")]
        public async Task FluxoAlvoNaoEncerra()
        {
            ApiConcluido();
            PrdConcluida(_fluxoApi, 10);
            var alvo = Correcao(20, _api, _aplicacao, _pessoa);
            PrdConcluida(alvo, 1);

            var r = await Servico().AoConcluirCorrecaoAsync(Contexto, alvo, Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackApi.Aberto, _rollbackApi.EncerradoPorFluxoId).Should().Be((true, (long?)null));
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
        }

        [Theory, DisplayName("15: rollback ainda não concluido (executando ou falhou) não é encerrado por um Fluxo posterior")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SoConcluidoEncerra(bool falhou)
        {
            EmExecucao(_acaoApi, _rollbackApi);
            if (falhou)
                _rollbackApi.Falhar(T0).IsSuccess.Should().BeTrue();

            var r = await Servico().AoConcluirCorrecaoAsync(Contexto, Correcao(40, _api, _aplicacao, _pessoa), Ct);

            r.IsSuccess.Should().BeTrue();
            (_rollbackApi.Aberto, _rollbackApi.EncerradoPorFluxoId).Should().Be((true, (long?)null));
        }

        [Fact, DisplayName("15: Projeto sem rollback aberto: nada a encerrar, sem gravar")]
        public async Task SemRollbackAberto()
        {
            var outroProjeto = Id(ProjetoEntity.Criar(AppId, 103, "grupo/outro", "outro", Stack.Dotnet), 12);
            _rollbacks.ObterAbertoDoProjetoAsync(12, Arg.Any<CancellationToken>()).Returns(Task.FromResult<RollbackDoProjetoEntity?>(null));

            var r = await Servico().AoConcluirCorrecaoAsync(Contexto, Correcao(40, outroProjeto, _aplicacao, _pessoa), Ct);

            r.IsSuccess.Should().BeTrue();
            _auditoria.DidNotReceiveWithAnyArgs().Registrar(default!, default, default, default, default, default!);
        }
    }
}
