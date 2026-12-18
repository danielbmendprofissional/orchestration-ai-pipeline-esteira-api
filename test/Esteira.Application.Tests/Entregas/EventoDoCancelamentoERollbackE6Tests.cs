using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Cancelamento;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Rollback;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    // E6.5 (spec 11, "Auditoria"): depois do commit, evento `EntregaAtualizada` (T1) para cancelamento e rollback; a falha do tempo real nunca desfaz a decisão.
    [Trait("Fatia", "E6")]
    public class EventoDoCancelamentoERollbackE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Motivo = "o negócio não quer mais essa entrega";
        private static readonly Guid AplicacaoPublica = Guid.NewGuid();

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly ICancelamentoDeFluxo _cancelamento = Substitute.For<ICancelamentoDeFluxo>();
        private readonly IRollbackDeProducao _rollback = Substitute.For<IRollbackDeProducao>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public EventoDoCancelamentoERollbackE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _usuario.Id.Returns("sub-bia");
            _usuario.Nome.Returns("Fulana");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), 4));
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Publicador]));
            _acesso.ObterPublicIdAsync(7, Arg.Any<CancellationToken>()).Returns(AplicacaoPublica);
            _uow.CommitAsync().Returns(_ => { _ordem.Add("commit"); return Task.CompletedTask; });
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns(_ => { _ordem.Add("evento"); return Task.CompletedTask; });
            _cancelamento.CancelarFluxoAsync(default!, default!, default!, default, default, default, default!, default).ReturnsForAnyArgs(Result.Sucesso());
            _cancelamento.CancelarEntregaAsync(default!, default!, default, default, default!, default).ReturnsForAnyArgs(Result.Sucesso());
            _rollback.PedirAsync(default!, default!, default, default, default, default).ReturnsForAnyArgs(Result.Sucesso());
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private CancelarFluxoHandler Cancelar() => new(_entregas, _autorizacao, _pessoas, _cancelamento, _uow, _usuario, _eventos, _acesso);
        private PedirRollbackHandler Reverter() => new(_entregas, _autorizacao, _pessoas, _rollback, _uow, _usuario, _eventos, _acesso);

        [Fact, DisplayName("E6.5: Cancelar Fluxo publica EntregaAtualizada (Aplicação, Entrega, Fluxo, fluxo/cancelado) depois do commit")]
        public async Task CancelarPublica()
        {
            var r = await Cancelar().Handle(new CancelarFluxoCommand(_entrega.PublicId, _fluxo.PublicId, "absorver", Motivo, null), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("commit", "evento");
            await _eventos.Received(1).PublicarAsync(
                Arg.Is<EventoDeTempoReal>(e => e is EntregaAtualizada && ((EntregaAtualizada)e).AplicacaoId == AplicacaoPublica && ((EntregaAtualizada)e).EntregaId == _entrega.PublicId
                    && ((EntregaAtualizada)e).FluxoId == _fluxo.PublicId && ((EntregaAtualizada)e).Etapa == "fluxo" && ((EntregaAtualizada)e).Estado == "cancelado"),
                Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("E6.5: Pedir Rollback publica EntregaAtualizada (fluxo/em-rollback) depois do commit")]
        public async Task RollbackPublica()
        {
            var r = await Reverter().Handle(new PedirRollbackCommand(_entrega.PublicId, _fluxo.PublicId, Motivo, false, null), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("commit", "evento");
            await _eventos.Received(1).PublicarAsync(
                Arg.Is<EventoDeTempoReal>(e => e is EntregaAtualizada && ((EntregaAtualizada)e).Etapa == "fluxo" && ((EntregaAtualizada)e).Estado == "em-rollback"),
                Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("E6.5: recusa do cancelamento não publica nada")]
        public async Task RecusaNaoPublica()
        {
            _cancelamento.CancelarFluxoAsync(default!, default!, default!, default, default, default, default!, default)
                .ReturnsForAnyArgs(Result.Falha(new Erro("cancelamento.fluxo-invalido", "x", TipoErro.Conflict)));

            var r = await Cancelar().Handle(new CancelarFluxoCommand(_entrega.PublicId, _fluxo.PublicId, "absorver", Motivo, null), Ct);

            r.IsSuccess.Should().BeFalse();
            await _eventos.DidNotReceiveWithAnyArgs().PublicarAsync(default!, default);
        }

        [Fact, DisplayName("E6.5: falha do tempo real nunca desfaz a decisão: o cancelamento segue com sucesso")]
        public async Task FalhaDoTempoRealNaoDesfaz()
        {
            _eventos.PublicarAsync(Arg.Any<EventoDeTempoReal>(), Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new InvalidOperationException("redis fora"));

            var r = await Cancelar().Handle(new CancelarFluxoCommand(_entrega.PublicId, _fluxo.PublicId, "absorver", Motivo, null), Ct);

            r.IsSuccess.Should().BeTrue();
        }
    }
}
