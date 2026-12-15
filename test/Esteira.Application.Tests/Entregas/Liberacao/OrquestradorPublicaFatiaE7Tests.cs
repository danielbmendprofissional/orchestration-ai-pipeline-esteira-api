using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.1 (critério 1): AoConcluirProducaoAsync chama AoPublicarFatiaAsync (só com Features:E7 ligada).
    [Trait("Fatia", "E7")]
    public class OrquestradorPublicaFatiaE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7, ProjetoId = 10, FluxoId = 30;
        private static readonly ContextoDaOrquestracao Contexto = new(AppId, 4, OrigemAuditoria.Pipeline);

        private sealed class OpcoesFalsas(bool e7) : IOpcoesDaOrquestracao
        {
            public bool E4Ligada => true;
            public bool E7Ligada { get; } = e7;
        }

        private sealed class Relogio : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => new(T0, TimeSpan.Zero);
        }

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IControleDeFlags _controle = Substitute.For<IControleDeFlags>();
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly FluxoEntity _fluxo;

        public OrquestradorPublicaFatiaE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub", "Quem", "a@x.com", T0), 3);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 1030);
            _fluxo = Id(entrega.Fluxos[0], FluxoId);

            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, entrega.PublicId));
            _controle.AoPublicarFatiaAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(Result.Sucesso()));
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador(bool e7 = true)
            => new(new OpcoesFalsas(e7), Substitute.For<IOcupacaoAmbienteRepositorio>(), Substitute.For<IFilaAmbienteRepositorio>(),
                Substitute.For<IAcaoBotRepositorio>(), _entregas, _projetos, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(),
                Substitute.For<IPublishEndpoint>(), new Relogio(), controleDeFlags: _controle);

        [Fact, DisplayName("1: prd concluida com Features:E7 chama AoPublicarFatiaAsync com o Fluxo")]
        public async Task Chama()
        {
            (await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();

            await _controle.Received(1).AoPublicarFatiaAsync(_fluxo, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("1: Features:E7 desligada não chama")]
        public async Task SemE7()
        {
            await Orquestrador(e7: false).AoConcluirProducaoAsync(Contexto, FluxoId, Ct);

            await _controle.DidNotReceiveWithAnyArgs().AoPublicarFatiaAsync(default!, default);
        }

        [Fact, DisplayName("1: falha do AoPublicarFatiaAsync sobe (a transação de quem concluiu desfaz tudo)")]
        public async Task FalhaSobe()
        {
            _controle.AoPublicarFatiaAsync(default!, default).ReturnsForAnyArgs(Task.FromResult(Result.Falha(new Erro("liberacao.x", "x", TipoErro.Conflict))));

            var r = await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct);

            r.Errors.Single().Code.Should().Be("liberacao.x");
        }
    }
}
