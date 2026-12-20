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
    // E6.2 (critério 1): o executor da Ação `cancelar-pipeline` de um Fluxo cancelado (Cancelamento) cancela a pipeline e apaga a tag fluxo/<id>.
    // GitLab falso; RegistrarProgressoDaAcao e ConclusaoDaAcaoBot são os de verdade.
    [Trait("Fatia", "E6")]
    public class ExecutorDeAcaoBotCancelarFluxoE6Tests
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

        public ExecutorDeAcaoBotCancelarFluxoE6Tests()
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


        [Fact, DisplayName("1: cancelar-pipeline de um Fluxo cancelado cancela a pipeline guardada, apaga a tag fluxo/<id> e confirma")]
        public async Task CanceladoApagaATag()
        {
            _fluxo.Cancelar(DestinoDoCodigo.Reverter, "o negócio não quer mais", "sub-pub", "Pub", Agora.AddMinutes(-6)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa);
            acao.RegistrarPipeline(8123);
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, 8123, Arg.Any<CancellationToken>())
                .Returns(Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(8123, "canceled")));
            _gitlab.ApagarTagAsync(Grupo, ProjetoGitLabId, Tag, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.Received(1).CancelarPipelineAsync(Grupo, ProjetoGitLabId, 8123, Arg.Any<CancellationToken>());
            await _gitlab.Received(1).ApagarTagAsync(Grupo, ProjetoGitLabId, Tag, Arg.Any<CancellationToken>());
            acao.Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }

        [Fact, DisplayName("1: Fluxo cancelado sem pipeline em curso (destino absorver): a Ação só apaga a tag")]
        public async Task CanceladoSemPipelineSoApagaATag()
        {
            _fluxo.Cancelar(DestinoDoCodigo.Absorver, "o negócio não quer mais", "sub-pub", "Pub", Agora.AddMinutes(-6)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa);
            _gitlab.ApagarTagAsync(Grupo, ProjetoGitLabId, Tag, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.Received(1).ApagarTagAsync(Grupo, ProjetoGitLabId, Tag, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("18: Fluxo só revertido com cancelar-pipeline pendente cancela a pipeline mas NÃO apaga a tag (o rollback usa a tag como ref)")]
        public async Task RevertidoNaoApagaATag()
        {
            _fluxo.RegistrarReversao(5, Agora.AddMinutes(-6)).IsSuccess.Should().BeTrue();
            var acao = Acao(TipoAcaoBot.CancelarPipeline, AmbienteDeploy.Qa);
            acao.RegistrarPipeline(8123);
            _gitlab.CancelarPipelineAsync(Grupo, ProjetoGitLabId, 8123, Arg.Any<CancellationToken>())
                .Returns(Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(8123, "canceled")));

            var r = await Executor().ExecutarAsync(acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.Concluida);
            await _gitlab.DidNotReceiveWithAnyArgs().ApagarTagAsync(default!, default, default!, default);
        }
    }
}
