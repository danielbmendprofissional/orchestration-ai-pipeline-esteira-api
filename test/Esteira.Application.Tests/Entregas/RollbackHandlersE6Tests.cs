using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Rollback;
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
    // E6.3 (spec 11): os handlers de Rollback e Voltar a Entrega: autorização, tradução do corpo, transação e corrida.
    [Trait("Fatia", "E6")]
    public class RollbackHandlersE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Motivo = "a versão publicada quebrou o checkout";

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IRollbackDeProducao _rollback = Substitute.For<IRollbackDeProducao>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public RollbackHandlersE6Tests()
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
            _rollback.PedirAsync(default!, default!, default, default, default, default)
                .ReturnsForAnyArgs(_ => { _ordem.Add("rollback-de-producao"); return Task.FromResult(Result.Sucesso()); });
            _rollback.VoltarEntregaAsync(default!, default!, default, default, default, default)
                .ReturnsForAnyArgs(_ => { _ordem.Add("rollback-de-producao"); return Task.FromResult(Result.Sucesso()); });
            Entrar(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private PedirRollbackHandler HandlerFluxo() => new(_entregas, _autorizacao, _pessoas, _rollback, _uow, _usuario);
        private VoltarEntregaHandler HandlerEntrega() => new(_entregas, _autorizacao, _pessoas, _rollback, _uow, _usuario);
        private PedirRollbackCommand CmdFluxo(bool? ignorar = null, string? motivoContract = null)
            => new(_entrega.PublicId, _fluxo.PublicId, Motivo, ignorar, motivoContract);

        [Fact, DisplayName("6: Publicador pede o rollback: begin, rollback, save, commit; o autor é a pessoa da sessão e não é MOR")]
        public async Task PublicadorPede()
        {
            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "rollback-de-producao", "save", "commit");
            await _rollback.Received(1).PedirAsync(new ContextoDoRollback(7, 4, "sub-bia", "Fulana", false), _fluxo, Motivo, false, null, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("8: o MOR (sem papel) pede com ignorarContract e motivo próprio; o contexto leva EhMor")]
        public async Task MorIgnoraContract()
        {
            Entrar(true);

            var r = await HandlerFluxo().Handle(CmdFluxo(true, "o MOR confirma"), Ct);

            r.IsSuccess.Should().BeTrue();
            await _rollback.Received(1).PedirAsync(new ContextoDoRollback(7, 4, "sub-bia", "Fulana", true), _fluxo, Motivo, true, "o MOR confirma", Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("6: Entrega e Fluxo inexistentes, ou sem papel na Aplicação, respondem o mesmo 404")]
        public async Task Nao404()
        {
            var inexistente = await HandlerFluxo().Handle(new PedirRollbackCommand(Guid.NewGuid(), Guid.NewGuid(), Motivo, null, null), Ct);
            var outroFluxo = await HandlerFluxo().Handle(new PedirRollbackCommand(_entrega.PublicId, Guid.NewGuid(), Motivo, null, null), Ct);
            Entrar(false);
            var semPapel = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            new[] { inexistente, outroFluxo, semPapel }.Should().OnlyContain(r => r.Errors[0].Code == "entrega.nao-encontrada" && r.Errors[0].Type == TipoErro.NotFound);
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Fact, DisplayName("6: papel sem a ação (Membro, Aprovador técnico) é 403; nada é chamado")]
        public async Task Sem403()
        {
            Entrar(false, PapelAplicacao.Membro, PapelAplicacao.AprovadorTecnico);

            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            await _uow.DidNotReceive().BeginTransactionAsync();
            await _rollback.DidNotReceiveWithAnyArgs().PedirAsync(default!, default!, default, default, default, default);
        }

        [Fact, DisplayName("6: recusa do rollback desfaz a transação e devolve o erro; nada é salvo")]
        public async Task RecusaFazRollback()
        {
            _rollback.PedirAsync(default!, default!, default, default, default, default)
                .ReturnsForAnyArgs(Task.FromResult(Result.Falha(RollbackErros.ProjetoEmRollback)));
            _ordem.Clear();

            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            r.Errors[0].Code.Should().Be("rollback.projeto-em-rollback");
            _ordem.Should().Equal("begin", "rollback");
        }

        [Fact, DisplayName("6: dois pedidos no mesmo Projeto: a violação do índice único vira 409 rollback.projeto-em-rollback, nunca exceção")]
        public async Task UnicidadeVira409()
        {
            _uow.SaveChangesAsync().Returns<int>(_ => throw new ViolacaoDeUnicidadeException("IX_RollbackDoProjeto_ProjetoId_Aberto"));

            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.projeto-em-rollback", TipoErro.Conflict));
            _ordem.Should().Contain("rollback").And.NotContain("commit");
        }

        [Fact, DisplayName("6: corrida de concorrência otimista vira 409 rollback.conflito, nunca exceção")]
        public async Task ConcorrenciaVira409()
        {
            _uow.CommitAsync().Returns(_ => throw new ConcorrenciaOtimistaException());

            var r = await HandlerFluxo().Handle(CmdFluxo(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.conflito", TipoErro.Conflict));
            _ordem.Should().Contain("rollback");
        }

        [Fact, DisplayName("10: voltar a Entrega chama o serviço da Entrega dentro da transação")]
        public async Task VoltaAEntrega()
        {
            var r = await HandlerEntrega().Handle(new VoltarEntregaCommand(_entrega.PublicId, Motivo, null, null), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "rollback-de-producao", "save", "commit");
            await _rollback.Received(1).VoltarEntregaAsync(new ContextoDoRollback(7, 4, "sub-bia", "Fulana", false), _entrega, Motivo, false, null, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("10: voltar a Entrega: 404 sem acesso e 403 sem papel, como no Fluxo")]
        public async Task EntregaAutorizacao()
        {
            Entrar(false);
            var semAcesso = await HandlerEntrega().Handle(new VoltarEntregaCommand(_entrega.PublicId, Motivo, null, null), Ct);
            Entrar(false, PapelAplicacao.Membro);
            var semPapel = await HandlerEntrega().Handle(new VoltarEntregaCommand(_entrega.PublicId, Motivo, null, null), Ct);
            var inexistente = await HandlerEntrega().Handle(new VoltarEntregaCommand(Guid.NewGuid(), Motivo, null, null), Ct);

            (semAcesso.Errors[0].Type, semPapel.Errors[0].Type, inexistente.Errors[0].Type).Should().Be((TipoErro.NotFound, TipoErro.Forbidden, TipoErro.NotFound));
        }
    }
}
