using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E4b.4 (critério 8): quando a prd conclui, o orquestrador grava a Ação `rotular` (outbox) do Fluxo com número; idempotente pela chave.
    [Trait("Fatia", "E4b")]
    public class OrquestradorRotularE4bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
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

        private readonly IAcaoBotRepositorio _acoes = Substitute.For<IAcaoBotRepositorio>();
        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IProjetoRepositorio _projetos = Substitute.For<IProjetoRepositorio>();
        private readonly IPublishEndpoint _publicador = Substitute.For<IPublishEndpoint>();
        private readonly ProjetoEntity _projeto = Id(ProjetoEntity.Criar(AppId, 101, "grupo/api", "api", Stack.Dotnet), ProjetoId);
        private readonly FluxoEntity _fluxo;

        public OrquestradorRotularE4bTests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value, 1030);
            _fluxo = Id(entrega.Fluxos[0], FluxoId);
            _fluxo.RegistrarSha("0123456789abcdef0123456789abcdef01234567");
            _fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();

            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(_projeto);
            _entregas.ObterFluxoParaDisparoAsync(FluxoId, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(_fluxo, entrega.PublicId));
            _acoes.AdicionarAsync(Arg.Any<AcaoBotEntity>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private OrquestradorDoFluxo Orquestrador(bool e4 = true, bool e4b = true)
            => new(new OpcoesFalsas(e4, e4b), Substitute.For<IOcupacaoAmbienteRepositorio>(), Substitute.For<IFilaAmbienteRepositorio>(),
                _acoes, _entregas, _projetos, Substitute.For<IUnitOfWork>(), Substitute.For<IAuditoria>(), _publicador, new Relogio());

        [Fact, DisplayName("8: prd concluida de Fluxo com versão grava a Ação rotular (producao, tentativa 0) e publica a mensagem")]
        public async Task GravaAAcaoRotular()
        {
            (await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();

            await _acoes.Received(1).AdicionarAsync(Arg.Is<AcaoBotEntity>(a =>
                a.Tipo == TipoAcaoBot.Rotular && a.Ambiente == AmbienteDeploy.Producao && a.FluxoId == FluxoId
                && a.ChaveIdempotencia == $"{AppId}:{FluxoId}:rotular:producao:0" && a.Estado == EstadoAcaoBot.Pedida), Arg.Any<CancellationToken>());
            await _publicador.Received(1).Publish(Arg.Is<AcaoBotPedida>(m => m.Tipo == "rotular"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("8: a tentativa de rótulo do Fluxo compõe a chave da Ação")]
        public async Task ChaveLevaATentativa()
        {
            _fluxo.RegistrarRotuloFalhou(T0);
            _fluxo.PrepararReaplicacaoDoRotulo().IsSuccess.Should().BeTrue();

            await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct);

            await _acoes.Received(1).AdicionarAsync(Arg.Is<AcaoBotEntity>(a => a.ChaveIdempotencia == $"{AppId}:{FluxoId}:rotular:producao:1"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("8: reentrega da prd concluida não cria segunda Ação rotular (mesma chave)")]
        public async Task Idempotente()
        {
            var existente = AcaoBotEntity.CriarDeFluxo(AppId, ProjetoId, FluxoId, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, 0, PessoaId, T0).Value;
            _acoes.ObterPorChaveAsync(existente.ChaveIdempotencia, Arg.Any<CancellationToken>()).Returns(existente);

            (await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();

            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
            await _publicador.DidNotReceiveWithAnyArgs().Publish(default(AcaoBotPedida)!, default);
        }

        [Fact, DisplayName("8: Fluxo sem versão não pede a Ação")]
        public async Task SemVersao()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-x", "X", "x@x.com", T0), 3);
            var entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(_projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", false)])], T0).Value, 1031);
            var semVersao = Id(entrega.Fluxos[0], 31);
            _entregas.ObterFluxoParaDisparoAsync(31, Arg.Any<CancellationToken>()).Returns(new FluxoParaDisparo(semVersao, entrega.PublicId));

            (await Orquestrador().AoConcluirProducaoAsync(Contexto, 31, Ct)).IsSuccess.Should().BeTrue();

            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("8: Fluxo já rotulado não pede a Ação")]
        public async Task JaRotulado()
        {
            _fluxo.RegistrarRotuloAplicado(T0);
            (await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("8: Fluxo Superado não pede a Ação")]
        public async Task Superado()
        {
            _fluxo.Superar(99, T0).IsSuccess.Should().BeTrue();
            (await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("16: Features:E4b desligada não pede a Ação")]
        public async Task FlagDesligada()
        {
            (await Orquestrador(e4b: false).AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("17: Projeto da própria Esteira não pede a Ação")]
        public async Task ProjetoDaPropriaEsteira()
        {
            var fallback = Id(ProjetoEntity.Criar(AppId, 102, "grupo/esteira-api", "esteira-api", Stack.Dotnet), ProjetoId);
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(fallback);

            (await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct)).IsSuccess.Should().BeTrue();

            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("14: exigirPedido: Projeto da própria Esteira não cria a Ação e falha em vez de fingir sucesso")]
        public async Task ExigirPedidoNaPropriaEsteira()
        {
            var fallback = Id(ProjetoEntity.Criar(AppId, 102, "grupo/esteira-api", "esteira-api", Stack.Dotnet), ProjetoId);
            _projetos.ObterPorIdAsync(ProjetoId, Arg.Any<CancellationToken>()).Returns(fallback);

            var r = await Orquestrador().AoConcluirProducaoAsync(Contexto, FluxoId, Ct, exigirPedido: true);

            r.Errors[0].Code.Should().Be("rotulo.reaplicacao-invalida");
            await _acoes.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }
    }
}
