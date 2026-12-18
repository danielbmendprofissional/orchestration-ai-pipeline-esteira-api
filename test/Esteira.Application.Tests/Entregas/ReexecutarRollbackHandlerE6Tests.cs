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
    // E6.4 (critério 13): o handler da rota Reexecutar do rollback: autorização (404/403), transação e corrida (409, nunca 500).
    [Trait("Fatia", "E6")]
    public class ReexecutarRollbackHandlerE6Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IRollbackDeProducao _rollback = Substitute.For<IRollbackDeProducao>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly List<string> _ordem = [];
        private readonly EntregaEntity _entrega;
        private readonly FluxoEntity _fluxo;

        public ReexecutarRollbackHandlerE6Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, 7);
            var abriu = Id(PessoaEntity.Criar("sub-abriu", "Quem Abriu", "a@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(7, 101, "grupo/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, abriu, [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)])], T0).Value, 20);
            _fluxo = Id(_entrega.Fluxos[0], 30);

            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _usuario.Id.Returns("sub-bia");
            _pessoas.ObterPorSubAsync("sub-bia", Arg.Any<CancellationToken>()).Returns(Id(PessoaEntity.Criar("sub-bia", "Fulana", "f@x.com", T0), 4));
            _uow.BeginTransactionAsync().Returns(_ => { _ordem.Add("begin"); return Task.CompletedTask; });
            _uow.SaveChangesAsync().Returns(_ => { _ordem.Add("save"); return Task.FromResult(1); });
            _uow.CommitAsync().Returns(_ => { _ordem.Add("commit"); return Task.CompletedTask; });
            _uow.RollbackAsync().Returns(_ => { _ordem.Add("rollback"); return Task.CompletedTask; });
            _rollback.ReexecutarAsync(default!, default!, default)
                .ReturnsForAnyArgs(_ => { _ordem.Add("reexecutar"); return Task.FromResult(Result.Sucesso()); });
            Entrar(false, PapelAplicacao.Publicador);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private ReexecutarRollbackHandler Handler() => new(_entregas, _autorizacao, _pessoas, _rollback, _uow, _usuario);
        private ReexecutarRollbackCommand Cmd() => new(_entrega.PublicId, _fluxo.PublicId);

        [Fact, DisplayName("13: Publicador reexecuta o rollback: begin, reexecutar, save, commit, com o autor da sessão")]
        public async Task PublicadorReexecuta()
        {
            var r = await Handler().Handle(Cmd(), Ct);

            r.IsSuccess.Should().BeTrue();
            _ordem.Should().Equal("begin", "reexecutar", "save", "commit");
            await _rollback.Received(1).ReexecutarAsync(new ContextoDoRollback(7, 4, "sub-bia", "Fulana", false), _fluxo, Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("13: o MOR (sem papel) também reexecuta")]
        public async Task MorReexecuta()
        {
            Entrar(true);

            (await Handler().Handle(Cmd(), Ct)).IsSuccess.Should().BeTrue();
        }

        [Fact, DisplayName("13: Entrega e Fluxo inexistentes, ou sem papel na Aplicação, respondem o mesmo 404")]
        public async Task Nao404()
        {
            var inexistente = await Handler().Handle(new ReexecutarRollbackCommand(Guid.NewGuid(), Guid.NewGuid()), Ct);
            var outroFluxo = await Handler().Handle(new ReexecutarRollbackCommand(_entrega.PublicId, Guid.NewGuid()), Ct);
            Entrar(false);
            var semPapel = await Handler().Handle(Cmd(), Ct);

            new[] { inexistente, outroFluxo, semPapel }.Should().OnlyContain(r => r.Errors[0].Code == "entrega.nao-encontrada" && r.Errors[0].Type == TipoErro.NotFound);
            await _uow.DidNotReceive().BeginTransactionAsync();
        }

        [Fact, DisplayName("13: papel sem a ação (Membro, Aprovador técnico) é 403; nada é chamado")]
        public async Task Sem403()
        {
            Entrar(false, PapelAplicacao.Membro, PapelAplicacao.AprovadorTecnico);

            var r = await Handler().Handle(Cmd(), Ct);

            r.Errors[0].Type.Should().Be(TipoErro.Forbidden);
            await _rollback.DidNotReceiveWithAnyArgs().ReexecutarAsync(default!, default!, default);
        }

        [Fact, DisplayName("13: rollback.reexecucao-invalida desfaz a transação e devolve 409; nada é salvo")]
        public async Task RecusaDesfaz()
        {
            _rollback.ReexecutarAsync(default!, default!, default).ReturnsForAnyArgs(Task.FromResult(Result.Falha(RollbackErros.ReexecucaoInvalida)));
            _ordem.Clear();

            var r = await Handler().Handle(Cmd(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.reexecucao-invalida", TipoErro.Conflict));
            _ordem.Should().Equal("begin", "rollback");
        }

        [Fact, DisplayName("13: dois Reexecutar simultâneos: a violação de unicidade (chave da Ação) vira 409 rollback.reexecucao-invalida, nunca exceção")]
        public async Task UnicidadeVira409()
        {
            _uow.SaveChangesAsync().Returns<int>(_ => throw new ViolacaoDeUnicidadeException("IX_AcaoBot_ChaveIdempotencia"));

            var r = await Handler().Handle(Cmd(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.reexecucao-invalida", TipoErro.Conflict));
            _ordem.Should().Contain("rollback").And.NotContain("commit");
        }

        [Fact, DisplayName("13: corrida de concorrência otimista (token do rollback) vira 409 rollback.conflito, nunca exceção")]
        public async Task ConcorrenciaVira409()
        {
            _uow.CommitAsync().Returns(_ => throw new ConcorrenciaOtimistaException());

            var r = await Handler().Handle(Cmd(), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("rollback.conflito", TipoErro.Conflict));
        }
    }
}
