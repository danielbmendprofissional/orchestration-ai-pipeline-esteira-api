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
    // E7.5: o executor da Ação `ler-flags` cria a pipeline `flag` com FLAG_READ_ONLY=true na tag do Fluxo e segue executando (o leitor conclui).
    [Trait("Fatia", "E7")]
    public class ExecutorDeAcaoBotLerFlagsE7Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 5, PessoaId = 9, ProjetoId = 71, ProjetoGitLabId = 7101, FluxoId = 100;
        private const string Grupo = "valuto";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private static readonly DateTime Agora = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly Guid _entregaPublicId = Guid.NewGuid();
        private readonly FluxoEntity _fluxo;
        private readonly AcaoBotEntity _acao;
        private IReadOnlyDictionary<string, string>? _variaveis;

        public ExecutorDeAcaoBotLerFlagsE7Tests()
        {
            var app = Definir(AplicacaoEntity.Criar("Valuto", "VAL", 10, Grupo).Value, AppId);
            var projeto = Definir(ProjetoEntity.Criar(AppId, ProjetoGitLabId, "valuto/api", "api", Stack.Dotnet), ProjetoId);
            var pessoa = Definir(PessoaEntity.Criar("sub-ana", "Ana", "ana@x.com", Agora), PessoaId);
            var entrega = EntregaEntity.Abrir(app, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], Agora.AddMinutes(-10)).Value;
            _fluxo = Definir(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha(Sha);
            _acao = Definir(AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.LerFlags, AmbienteDeploy.Producao, 0, PessoaId, Agora.AddMinutes(-9)).Value, 1);

            _acoes.ObterPorPublicIdAsync(_acao.PublicId, Arg.Any<CancellationToken>()).Returns(_acao);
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
                    _variaveis = c.ArgAt<IReadOnlyDictionary<string, string>>(4);
                    return Result<long>.Sucesso(9700);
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

        [Fact, DisplayName("18: ler-flags cria a pipeline flag com FLAG_READ_ONLY=true e segue executando com a pipeline registrada")]
        public async Task CriaAPipelineDeLeitura()
        {
            var relogio = new RelogioFixo();
            var progresso = new RegistrarProgressoDaAcao(_acoes, _acesso, _uow, Substitute.For<IAuditoria>(), Substitute.For<IDescarteDoPainel>(), relogio,
                Substitute.For<Esteira.Application.Eventos.IPublicadorDeEventos>());
            var contexto = new ContextoGitLabDaAcao(_aplicacoes, _projetos, new FakeLogger<ContextoGitLabDaAcao>());
            var conclusao = new ConclusaoDaAcaoBot(_acoes, _aplicacoes, _projetos, _gitlab, progresso, Substitute.For<IPublishEndpoint>(),
                new FakeLogger<ConclusaoDaAcaoBot>(), _entregas, _uow, relogio);
            var executor = new ExecutorDeAcaoBot(_acoes, Substitute.For<IPessoaRepositorio>(), _gitlab, progresso, contexto, conclusao, _uow, relogio,
                new FakeLogger<ExecutorDeAcaoBot>(), _entregas);

            var r = await executor.ExecutarAsync(_acao.PublicId, Ct);

            r.Situacao.Should().Be(SituacaoDaExecucao.AguardandoPipeline);
            _variaveis.Should().BeEquivalentTo(new Dictionary<string, string>
            {
                ["PIPELINE_PROCESS"] = "flag",
                ["PIPELINE_ENV"] = "production",
                ["FLAG_READ_ONLY"] = "true",
                ["ENTREGA_ID"] = _entregaPublicId.ToString(),
                ["FLUXO_ID"] = _fluxo.PublicId.ToString(),
                ["ARTEFATO_SHA"] = Sha,
            });
            (_acao.PipelineId, _acao.Estado).Should().Be((9700L, EstadoAcaoBot.Executando));
        }
    }
}
