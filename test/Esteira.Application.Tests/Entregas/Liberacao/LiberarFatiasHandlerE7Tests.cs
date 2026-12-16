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
    // E7.2 (critérios 4 a 6): o comando Liberar. Papel (Aprovador de negócio ou MOR), 404/403, transação e tradução da corrida em 409.
    [Trait("Fatia", "E7")]
    public class LiberarFatiasHandlerE7Tests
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

        public LiberarFatiasHandlerE7Tests()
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
            _controle.DecidirLiberacaoAsync(Arg.Any<EntregaEntity>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Sucesso());
            Entrar(false, PapelAplicacao.AprovadorNegocio);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private Task<Result<LiberacaoDecididaDto>> Liberar(IReadOnlyList<string>? fatias = null, Guid? entregaId = null)
            => new LiberarFatiasHandler(_entregas, _autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos)
                .Handle(new LiberarFatiasCommand(entregaId ?? _entrega.PublicId, fatias ?? ["B3"]), Ct);

        [Theory, DisplayName("4: Aprovador de negócio ou MOR libera: decide na transação e responde com a Entrega e as Fatias")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Libera(bool mor)
        {
            Entrar(mor, mor ? [] : [PapelAplicacao.AprovadorNegocio]);
            if (mor)
                _usuario.EhMor.Returns(true);

            var r = await Liberar([" b3 ", "B3"]);

            r.IsSuccess.Should().BeTrue();
            r.Value.EntregaId.Should().Be(_entrega.PublicId);
            r.Value.Fatias.Should().Equal("B3");
            await _controle.Received(1).DecidirLiberacaoAsync(_entrega, Arg.Is<IReadOnlyList<string>>(l => l.SequenceEqual(new[] { "B3" })),
                Arg.Is<ContextoDaLiberacao>(c => c.AplicacaoId == AppId && c.PessoaId == 3 && c.Sub == "sub-9" && c.Nome == "Beto" && c.EhMor == mor), Arg.Any<CancellationToken>());
            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("20: o motivo da autoaprovação vai ao controle no contexto da decisão")]
        public async Task MotivoDaAutoaprovacaoVaiNoContexto()
        {
            var r = await new LiberarFatiasHandler(_entregas, _autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos)
                .Handle(new LiberarFatiasCommand(_entrega.PublicId, ["B3"], "Sou o único responsável pela decisão hoje"), Ct);

            r.IsSuccess.Should().BeTrue();
            await _controle.Received(1).DecidirLiberacaoAsync(_entrega, Arg.Any<IReadOnlyList<string>>(),
                Arg.Is<ContextoDaLiberacao>(c => c.MotivoAutoaprovacao == "Sou o único responsável pela decisão hoje"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("4: a resposta reflete a Entrega depois da decisão: sem Fatia a esperar (só Projeto da Esteira) a Entrega já está concluída")]
        public async Task RespostaRefleteEntregaConcluida()
        {
            foreach (var f in _entrega.Fluxos)
            {
                f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0);
                f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(1));
            }

            _controle.DecidirLiberacaoAsync(Arg.Any<EntregaEntity>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    typeof(EntregaEntity).GetProperty(nameof(EntregaEntity.LiberacaoDecididaEm))!.SetValue(_entrega, T0);
                    typeof(EntregaEntity).GetProperty(nameof(EntregaEntity.Situacao))!.SetValue(_entrega, SituacaoEntrega.Encerrada);
                    return Result.Sucesso();
                });

            var r = await Liberar();

            r.Value.Estado.Should().Be("concluida");
        }

        [Fact, DisplayName("5: lista vazia é válida e segue o mesmo caminho")]
        public async Task ListaVazia()
        {
            var r = await Liberar([]);

            r.IsSuccess.Should().BeTrue();
            r.Value.Fatias.Should().BeEmpty();
            await _uow.Received(1).CommitAsync();
        }

        [Fact, DisplayName("4: corpo sem a lista: 422 liberacao.corpo-invalido, nada decidido")]
        public async Task SemLista()
        {
            var r = await new LiberarFatiasHandler(_entregas, _autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos)
                .Handle(new LiberarFatiasCommand(_entrega.PublicId, null), Ct);

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.corpo-invalido", TipoErro.Failure));
            await _controle.DidNotReceiveWithAnyArgs().DecidirLiberacaoAsync(default!, default!, default!, default);
        }

        [Fact, DisplayName("4: Entrega inexistente e pessoa sem papel respondem o mesmo 404")]
        public async Task NaoEncontradaESemPapel()
        {
            var inexistente = await Liberar(entregaId: Guid.NewGuid());
            Entrar(false);
            var semPapel = await Liberar();

            inexistente.Errors[0].Should().Be(EntregaErros.NaoEncontrada);
            semPapel.Errors[0].Should().Be(EntregaErros.NaoEncontrada);
            await _controle.DidNotReceiveWithAnyArgs().DecidirLiberacaoAsync(default!, default!, default!, default);
        }

        [Theory, DisplayName("4: Membro, Aprovador técnico e Publicador não liberam: 403 acesso.papel-insuficiente")]
        [InlineData(PapelAplicacao.Membro)]
        [InlineData(PapelAplicacao.AprovadorTecnico)]
        [InlineData(PapelAplicacao.Publicador)]
        public async Task SemPermissao(PapelAplicacao papel)
        {
            Entrar(false, papel);

            var r = await Liberar();

            r.Errors[0].Should().Be(AutorizacaoAplicacao.PapelInsuficiente);
            await _controle.DidNotReceiveWithAnyArgs().DecidirLiberacaoAsync(default!, default!, default!, default);
        }

        [Fact, DisplayName("6: recusa do controle (ex.: já decidida) desfaz a transação e devolve o erro como veio")]
        public async Task RecusaDesfaz()
        {
            var erro = new Erro("liberacao.ja-decidida", "Já decidida.", TipoErro.Conflict);
            _controle.DecidirLiberacaoAsync(Arg.Any<EntregaEntity>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(erro));

            var r = await Liberar();

            r.Errors[0].Should().Be(erro);
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
            _uow.Received(1).DescartarRastreamento();
        }

        [Theory, DisplayName("6: duas decisões simultâneas: o perdedor da corrida recebe 409 liberacao.conflito, nunca 500")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CorridaViraConflito(bool concorrencia)
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw (concorrencia ? new ConcorrenciaOtimistaException() : new ViolacaoDeUnicidadeException("ix")));

            var r = await Liberar();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.conflito", TipoErro.Conflict));
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
        }
    }
}
