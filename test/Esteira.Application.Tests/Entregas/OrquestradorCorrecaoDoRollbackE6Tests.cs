using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Rollback;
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
    // E6.4 (critério 15): AoConcluirProducaoAsync chama AoConcluirCorrecaoAsync (o fim da trava "em rollback"); a versão do Fluxo seguinte sai da maior
    // já publicada, inclusive a do Fluxo revertido (ADR-0023). Portas substituídas.
    [Trait("Fatia", "E6")]
    public class OrquestradorCorrecaoDoRollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, PessoaId = 4, ProjetoId = 10, FluxoId = 30;
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, PessoaId, OrigemAuditoria.Pipeline);

        private sealed class OpcoesFalsas(bool e4, bool e4b) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada { get; } = e4;
            public bool E4bLigada { get; } = e4b;
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0, TimeSpan.Zero);
        }

        private readonly IRollbackDeProducao _rollback = Substitute.For<IRollbackDeProducao>();
        private readonly IOcupacaoAmbienteRepositorio _ocupacoes = Substitute.For<IOcupacaoAmbienteRepositorio>();
        private readonly IFilaAmbienteRepositorio _fila = Substitute.For<IFilaAmbienteRepositorio>();
        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly FluxoEntity _fluxo;

        public OrquestradorCorrecaoDoRollbackE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value, 1030);
            _fluxo = Id(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha("0123456789abcdef0123456789abcdef01234567");

            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, entrega.PublicId));
            _acoes.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            _ocupacoes.ReservarAsync(default, default, default, default, default).ReturnsForAnyArgs(Task.FromResult(Result.Sucesso()));
            _ocupacoes.LiberarAsync(default, default, default, default).ReturnsForAnyArgs(Task.FromResult(Result.Falha(new Erro("ocupacao.nao-ocupa", "x", TipoErro.Conflict))));
            _fila.ListarAsync(default, default, default).ReturnsForAnyArgs(Task.FromResult<IReadOnlyList<FilaAmbienteEntity>>([]));
            _rollback.AoConcluirCorrecaoAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Result.Sucesso()));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador(bool e4 = true, bool e4b = true)
            => new(new OpcoesFalsas(e4, e4b), _ocupacoes, _fila,
                _acoes, _entregas, _projetos, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(), _publicador, new Relogio(),
                rollbackDeProducao: _rollback);

        [Theory, DisplayName("15: prd concluida chama AoConcluirCorrecaoAsync com o contexto e o Fluxo, com ou sem a versão (E4b)")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task ChamaACorrecao(bool e4b)
        {
            (await Orquestrador(e4b: e4b).AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();

            await _rollback.Received(1).AoConcluirCorrecaoAsync(Contexto, _fluxo, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("15: recusa do encerramento sobe como falha (a transação de quem concluiu a produção desfaz tudo)")]
        public async Task RecusaSobe()
        {
            _rollback.AoConcluirCorrecaoAsync(default!, default!, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(new Erro("rollback.transicao-invalida", "x", TipoErro.Conflict))));

            var r = await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct);

            r.Errors[0].Code.Should().Be("rollback.transicao-invalida");
        }

        [Fact, DisplayName("15: com Features:E4 desligada o orquestrador é inerte e não encerra nada")]
        public async Task InertoSemE4()
        {
            (await Orquestrador(e4: false).AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();

            await _rollback.DidNotReceiveWithAnyArgs().AoConcluirCorrecaoAsync(default!, default!, default);
        }

        [Fact, DisplayName("15: a próxima versão sai da MAIOR já publicada, inclusive a do Fluxo revertido (1.2.0 revertida, 1.1.0 vigente: o novo Minor é 1.3.0)")]
        public async Task VersaoSaiDaMaiorInclusiveARevertida()
        {
            _entregas.ListarVersoesDoProjetoAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<string>>(["1.1.0", "1.2.0"]));
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 3);
            var proxima = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("C1", false)])], T0).Value.Fluxos[0], 40);

            (await Orquestrador().AoConfirmarProducaoAsync(Contexto, proxima, Ct)).IsSuccess.Should().BeTrue();

            proxima.Versao.Should().Be("1.3.0");
        }
    }
}
