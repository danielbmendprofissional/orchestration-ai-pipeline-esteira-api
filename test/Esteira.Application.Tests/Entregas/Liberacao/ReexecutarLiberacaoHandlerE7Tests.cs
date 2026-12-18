using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E7.3 (critério 13): o comando Reexecutar a Liberação da Fatia. Papel (Aprovador de negócio ou MOR), 404/403, transação, recusa do controle
    // (409 liberacao.reexecucao-invalida) e a corrida virando 409, nunca 500.
    [Trait("Fatia", "E7")]
    public class ReexecutarLiberacaoHandlerE7Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;

        private readonly IEntregaRepositorio _entregas = Substitute.For<IEntregaRepositorio>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IControleDeFlags _controle = Substitute.For<IControleDeFlags>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly EntregaEntity _entrega;

        public ReexecutarLiberacaoHandlerE7Tests()
        {
            var aplicacao = Id(AplicacaoEntity.Criar("App", "APP", 1, "g").Value, AppId);
            var pessoa = Id(PessoaEntity.Criar("sub-9", "Beto", "b@x.com", T0), 3);
            var projeto = Id(ProjetoEntity.Criar(AppId, 101, "g/api", "api", Stack.Dotnet), 10);
            _entrega = Id(EntregaEntity.Abrir(aplicacao, pessoa,
                [new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B3", true)])], T0).Value, 20);
            _entregas.ObterPorPublicIdAsync(_entrega.PublicId, Arg.Any<CancellationToken>()).Returns(_entrega);
            _pessoas.ObterPorSubAsync("sub-9", Arg.Any<CancellationToken>()).Returns(pessoa);
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _controle.ReexecutarLiberacaoAsync(Arg.Any<EntregaEntity>(), Arg.Any<string>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            Entrar(false, PapelAplicacao.AprovadorNegocio);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private Task<Result<LiberacaoDecididaDto>> Reexecutar(Guid? entregaId = null)
            => new ReexecutarLiberacaoHandler(_entregas, _autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos)
                .Handle(new ReexecutarLiberacaoCommand(entregaId ?? _entrega.PublicId, " b3 "), Ct);

        [Theory, DisplayName("13: Aprovador de negócio ou MOR reexecuta: o controle roda na transação com o código normalizado e a Fatia volta a liberando")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Reexecuta(bool mor)
        {
            Entrar(mor, mor ? [] : [PapelAplicacao.AprovadorNegocio]);

            var r = await Reexecutar();

            r.IsSuccess.Should().BeTrue();
            (r.Value.EntregaId, r.Value.Estado).Should().Be((_entrega.PublicId, "em-andamento"));
            r.Value.Fatias.Should().Equal("B3");
            await _controle.Received(1).ReexecutarLiberacaoAsync(_entrega, "B3",
                Arg.Is<ContextoDaLiberacao>(c => c.AplicacaoId == AppId && c.PessoaId == 3 && c.Sub == "sub-9"), Arg.Any<CancellationToken>());
            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("E7.4 review C1: se a Reexecução encerrou a Entrega (nada pendente), a resposta traz o estado reavaliado, não liberando")]
        public async Task EstadoDepoisDeEncerrar()
        {
            var fluxo = _entrega.Fluxos[0];
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0);
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1));
            _entrega.RegistrarDecisaoDeLiberacao("sub-9", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
            _controle.ReexecutarLiberacaoAsync(Arg.Any<EntregaEntity>(), Arg.Any<string>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(_ => { _entrega.EncerrarSeConcluida([EstadoLiberacao.Liberada]); return Result.Sucesso(); });

            var r = await Reexecutar();

            r.IsSuccess.Should().BeTrue();
            _entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
            r.Value.Estado.Should().Be("concluida");
        }

        [Fact, DisplayName("13: Entrega inexistente e pessoa sem papel respondem o mesmo 404")]
        public async Task NaoEncontradaESemPapel()
        {
            var inexistente = await Reexecutar(Guid.NewGuid());
            Entrar(false);
            var semPapel = await Reexecutar();

            inexistente.Errors[0].Should().Be(EntregaErros.NaoEncontrada);
            semPapel.Errors[0].Should().Be(EntregaErros.NaoEncontrada);
        }

        [Theory, DisplayName("13: Membro, Aprovador técnico e Publicador não reexecutam a Liberação: 403")]
        [InlineData(PapelAplicacao.Membro)]
        [InlineData(PapelAplicacao.AprovadorTecnico)]
        [InlineData(PapelAplicacao.Publicador)]
        public async Task SemPermissao(PapelAplicacao papel)
        {
            Entrar(false, papel);

            var r = await Reexecutar();

            r.Errors[0].Should().Be(AutorizacaoAplicacao.PapelInsuficiente);
            await _controle.DidNotReceiveWithAnyArgs().ReexecutarLiberacaoAsync(default!, default!, default!, default);
        }

        [Fact, DisplayName("13: Fatia em outro estado: o 409 liberacao.reexecucao-invalida do controle desfaz a transação")]
        public async Task RecusaDesfaz()
        {
            var erro = LiberacaoErros.ReexecucaoInvalida;
            _controle.ReexecutarLiberacaoAsync(Arg.Any<EntregaEntity>(), Arg.Any<string>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(erro));

            var r = await Reexecutar();

            r.Errors[0].Should().Be(erro);
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
            _uow.Received(1).DescartarRastreamento();
        }

        [Theory, DisplayName("13: duas reexecuções simultâneas: a perdedora recebe 409 liberacao.conflito, nunca 500")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CorridaViraConflito(bool concorrencia)
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw (concorrencia ? new ConcorrenciaOtimistaException() : new ViolacaoDeUnicidadeException("ix")));

            var r = await Reexecutar();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.conflito", TipoErro.Conflict));
            await _uow.Received(1).RollbackAsync();
        }
    }
}
