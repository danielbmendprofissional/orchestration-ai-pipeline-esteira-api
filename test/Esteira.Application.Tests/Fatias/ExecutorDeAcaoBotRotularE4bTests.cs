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
    // E4b.4 (critério 9): o executor da Ação `rotular`: tag `fluxo/<id>`, pipeline por trigger com o processo `rotulo`, reentrega
    // idempotente, Fluxo Superado ou já rotulado confirma sem disparar. Falha do rótulo não mexe na Etapa. GitLab falso.
    [Trait("Fatia", "E4b")]
    public class ExecutorDeAcaoBotRotularE4bTests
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
        private readonly AcaoBotEntity _acao;
        private IReadOnlyDictionary<string, string>? _variaveis;
        private string? _refDaPipeline;

        public ExecutorDeAcaoBotRotularE4bTests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(Sha);
            _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.4.0").Value).IsSuccess.Should().BeTrue();

            _acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, 0, PessoaId, Agora.AddMinutes(-9)).Value, 1);

            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            _projetos.ProjetosDaAplicacaoAsync(AppId, Arg.Any<CancellationToken>()).Returns([projeto]);
            _acoes.ObterPorPublicIdAsync(_acao.PublicId, Arg.Any<CancellationToken>()).Returns(_acao);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(_appPublicId);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, _entregaPublicId));
            _uow.SaveChangesAsync().Returns(1);

            _gitlab.ObterShaDaTagAsync(Grupo, ProjetoGitLabId, "1.4.0", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(null));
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
                    return Result<long>.Sucesso(9501);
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

        private string Tag => $"fluxo/{_fluxo.PublicId}";

        private async Task NenhumaPipelineCriadaAsync()
            => await _gitlab.DidNotReceiveWithAnyArgs().CriarPipelinePorTriggerAsync(default!, default, default!, default!, default!, default);

        [Fact, DisplayName("9: a pipeline de produção já criou a tag X.Y.Z no commit: grava o rótulo e confirma, sem pipeline")]
        public async Task RotuladoNaProducao()
        {
            _gitlab.ObterShaDaTagAsync(Grupo, ProjetoGitLabId, "1.4.0", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(Sha));

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            _fluxo.RotuladoEm.Should().Be(Agora);
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await NenhumaPipelineCriadaAsync();
        }

        [Fact, DisplayName("9: rotular garante a tag fluxo/<id> no SHA do Fluxo e dispara a pipeline da tag com o processo rotulo e as variáveis do contrato")]
        public async Task CriaATagEDisparaORotulo()
        {
            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.Received(1).CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>());
            _refDaPipeline.Should().Be(Tag);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "rotulo",
                ["PIPELINE_TITULO"] = _variaveis!["PIPELINE_TITULO"],
                ["ARTEFATO_SHA"] = Sha,
                ["PIPELINE_VERSION"] = "1.4.0",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
            });
            _acao.PipelineId.Should().Be(9501);
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("9: reentrega da Ação com PipelineId confirma sem criar segunda pipeline")]
        public async Task ReentregaNaoDisparaDeNovo()
        {
            _acao.Iniciar(Agora).IsSuccess.Should().BeTrue();
            _acao.RegistrarPipeline(9501);

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await NenhumaPipelineCriadaAsync();
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("9: Fluxo Superado confirma a Ação sem tag nem pipeline")]
        public async Task Superado_ConfirmaSemDisparar()
        {
            _fluxo.Superar(999, Agora).IsSuccess.Should().BeTrue();

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await NenhumaPipelineCriadaAsync();
            await _gitlab.DidNotReceiveWithAnyArgs().CriarTagAsync(default!, default, default!, default!, default);
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("9: Fluxo já rotulado confirma a Ação sem disparar")]
        public async Task JaRotulado_ConfirmaSemDisparar()
        {
            _fluxo.RegistrarRotuloAplicado(Agora);

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await NenhumaPipelineCriadaAsync();
            _acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("9: Fluxo Superado no banco entre o início e a pipeline confirma sem disparar")]
        public async Task SuperadoNoBanco_ConfirmaSemDisparar()
        {
            _entregas.FluxoSuperadoNoBancoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(true);

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await NenhumaPipelineCriadaAsync();
            await _gitlab.Received(1).ApagarTriggerTokenAsync(Grupo, ProjetoGitLabId, 55, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("9: tag em outro SHA (gitlab.tag-ja-existe) falha a Ação sem tocar a Etapa prd")]
        public async Task TagEmOutroSha_FalhaSemMexerNaEtapa()
        {
            _gitlab.CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("gitlab.tag-ja-existe", "x", TipoErro.Conflict)));
            var prd = _fluxo.Etapa(EtapaDoFluxo.Prd);
            var antes = prd.Estado;

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            r.CodigoErro.Should().Be("gitlab.tag-ja-existe");
            _acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            prd.Estado.Should().Be(antes);
            _fluxo.Etapa(EtapaDoFluxo.Prd).CodigoFalha.Should().BeNull("falha do rótulo não reabre nem falha a produção");
            await NenhumaPipelineCriadaAsync();
        }

        [Fact, DisplayName("9: sem trigger token a Ação falha com acao-bot.sem-trigger-token e a Etapa prd não muda")]
        public async Task SemTriggerToken()
        {
            _gitlab.CriarTriggerTokenAsync(Grupo, ProjetoGitLabId, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Result<TriggerTokenGitLabDto>.Falha(new Erro("gitlab.sem-permissao", "x", TipoErro.Forbidden)));
            var antes = _fluxo.Etapa(EtapaDoFluxo.Prd).Estado;

            var r = await Executor().ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            r.CodigoErro.Should().Be("acao-bot.sem-trigger-token");
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(antes);
            await NenhumaPipelineCriadaAsync();
        }

        [Fact, DisplayName("9: GitLab fora (gitlab.indisponivel) é transitório: a Ação segue executando para o retry")]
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

        [Fact, DisplayName("9: retry esgotado vira falhou com gitlab.indisponivel, sem mexer na Etapa prd")]
        public async Task RetryEsgotado()
        {
            _gitlab.CriarTagAsync(Grupo, ProjetoGitLabId, Tag, Sha, Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Unavailable)));
            var antes = _fluxo.Etapa(EtapaDoFluxo.Prd).Estado;

            var r = await Executor().ExecutarAsync(_acao.PublicId, 3, 3, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Falhou);
            _acao.Estado.Should().Be(EstadoAcaoBot.Falhou);
            _fluxo.Etapa(EtapaDoFluxo.Prd).Estado.Should().Be(antes);
        }
    }
}
