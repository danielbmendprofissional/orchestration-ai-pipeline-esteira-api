using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Cancelamento;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Fatias.Decisoes;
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
    // E6.2 (spec 11): os handlers de Cancelar Fluxo e Cancelar Entrega: autorização, tradução do corpo, transação e corrida.
    [Trait("Fatia", "E6")]
    public class CancelarHandlersE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Motivo = "o negócio não quer mais essa entrega";

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly ICancelamentoDeFluxo _cancelamento = Substitute.For<ICancelamentoDeFluxo>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public CancelarHandlersE6Tests()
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
            _uow.BeginTransactionAsync().Returns(_ => { _ordem.Add("begin"); return Task.CompletedTask; });
            _uow.SaveChangesAsync().Returns(_ => { _ordem.Add("save"); return Task.FromResult(1); });
            _uow.CommitAsync().Returns(_ => { _ordem.Add("commit"); return Task.CompletedTask; });
            _uow.RollbackAsync().Returns(_ => { _ordem.Add("rollback"); return Task.CompletedTask; });
            _cancelamento.CancelarFluxoAsync(default!, default!, default!, default, default, default, default!, default)
                .ReturnsForAnyArgs(_ => { _ordem.Add("cancelamento"); return Task.FromResult(Result.Sucesso()); });
            _cancelamento.CancelarEntregaAsync(default!, default!, default, default, default!, default)
                .ReturnsForAnyArgs(_ => { _ordem.Add("cancelamento"); return Task.FromResult(Result.Sucesso()); });
            Entrar(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private CancelarFluxoHandler HandlerFluxo() => new(_entregas, _autorizacao, _pessoas, _cancelamento, _uow, _usuario);
        private CancelarEntregaHandler HandlerEntrega() => new(_entregas, _autorizacao, _pessoas, _cancelamento, _uow, _usuario);
        private CancelarFluxoCommand CmdFluxo(string? destino = "reverter", string? motivo = Motivo, string? escopo = null)
            => new(_entrega.PublicId, _fluxo.PublicId, destino, motivo, escopo);

        [Fact, DisplayName("1: Publicador cancela o Fluxo: begin, cancelamento, save, commit; o autor é a pessoa da sessão")]
        public async Task PublicadorCancela()
        {
            var r = await HandlerFluxo().Handle(CmdFluxo("absorver", escopo: "desvincular"), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "cancelamento", "save", "commit");
            await _cancelamento.Received(1).CancelarFluxoAsync(
                new ContextoDaOrquestracao(7, 4), _entrega, _fluxo, DestinoDoCodigo.Absorver, Motivo, EscopoDoCancelamento.Desvincular,
                new AutorDoCancelamento("sub-bia", "Fulana"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("1: MOR cancela mesmo sem papel na Aplicação")]
        public async Task MorCancela()
        {
            Entrar(true);

            (await HandlerFluxo().Handle(CmdFluxo(), Ct)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("1: Entrega e Fluxo inexistentes, ou sem papel na Aplicação, respondem o mesmo 404")]
        public async Task Nao404()
        {
            var inexistente = await HandlerFluxo().Handle(new CancelarFluxoCommand(Guid.NewGuid(), Guid.NewGuid(), "reverter", Motivo, null), Ct);
            var outroFluxo = await HandlerFluxo().Handle(new CancelarFluxoCommand(_entrega.PublicId, Guid.NewGuid(), "reverter", Motivo, null), Ct);
            Entrar(false);
            var semPapel = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            new[] { inexistente, outroFluxo, semPapel }.Should().OnlyContain(r => r.Errors[0].Code == "entrega.nao-encontrada" && r.Errors[0].Type == TipoErro.NotFound);
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Fact, DisplayName("1: papel sem a ação (Membro, Aprovador técnico) é 403; nada é chamado")]
        public async Task Sem403()
        {
            Entrar(false, PapelAplicacao.Membro, PapelAplicacao.AprovadorTecnico);

            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Theory, DisplayName("1: destino ou escopo fora do vocabulário é 400 e nada é chamado")]
        [InlineData(null, null, "cancelamento.destino-invalido")]
        [InlineData("apagar", null, "cancelamento.destino-invalido")]
        [InlineData("reverter", "tudo", "cancelamento.escopo-invalido")]
        public async Task CorpoInvalido(string? destino, string? escopo, string codigo)
        {
            var r = await HandlerFluxo().Handle(CmdFluxo(destino, escopo: escopo), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be((codigo, TipoErro.Validation));
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Fact, DisplayName("2: recusa do cancelamento desfaz a transação (rollback) e devolve o erro; nada é salvo")]
        public async Task RecusaFazRollback()
        {
            _cancelamento.CancelarFluxoAsync(default!, default!, default!, default, default, default, default!, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(CancelamentoErros.Dependente)));
            _ordem.Clear();  // rearmar o stub dispara o callback anterior uma vez

            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            r.Errors[0].Code.Should().Be("cancelamento.dependente");
            _ordem.Should().Equal("begin", "rollback");
        }

        [Fact, DisplayName("2: corrida (concorrência otimista ou unicidade) vira 409 cancelamento.fluxo-invalido, nunca exceção")]
        public async Task CorridaVira409()
        {
            _uow.SaveChangesAsync().Returns<int>(_ => throw new ConcorrenciaOtimistaException());

            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("cancelamento.fluxo-invalido", TipoErro.Conflict));
            _ordem.Should().Contain("rollback");
        }

        [Fact, DisplayName("4: Cancelar Entrega inteira chama o cancelamento da Entrega dentro da transação")]
        public async Task CancelaEntrega()
        {
            var r = await HandlerEntrega().Handle(new CancelarEntregaCommand(_entrega.PublicId, "absorver", Motivo), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "cancelamento", "save", "commit");
            await _cancelamento.Received(1).CancelarEntregaAsync(
                new ContextoDaOrquestracao(7, 4), _entrega, DestinoDoCodigo.Absorver, Motivo, new AutorDoCancelamento("sub-bia", "Fulana"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("4: Cancelar Entrega: 404 sem acesso e 403 sem papel, como no Fluxo")]
        public async Task EntregaAutorizacao()
        {
            Entrar(false);
            var semAcesso = await HandlerEntrega().Handle(new CancelarEntregaCommand(_entrega.PublicId, "reverter", Motivo), Ct);
            Entrar(false, PapelAplicacao.Membro);
            var semPapel = await HandlerEntrega().Handle(new CancelarEntregaCommand(_entrega.PublicId, "reverter", Motivo), Ct);

            (semAcesso.Errors[0].Type, semPapel.Errors[0].Type).Should().Be((TipoErro.NotFound, TipoErro.Forbidden));
        }
    }
}
