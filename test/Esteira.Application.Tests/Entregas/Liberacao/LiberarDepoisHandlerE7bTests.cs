using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Liberacao;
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
    // E7b.2: o comando Liberar depois. Papel (Aprovador de negócio ou MOR), 404/403, transação, recusa do controle, corrida virando 409 e evento depois do commit.
    [Trait("Fatia", "E7b")]
    public class LiberarDepoisHandlerE7bTests
    {
        private static readonly DateTime T0 = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long AppId = 7;
        private static readonly Guid AppPublica = Guid.NewGuid();

        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IPessoaRepositorio _pessoas = Substitute.For<IPessoaRepositorio>();
        private readonly IControleDeFlags _controle = Substitute.For<IControleDeFlags>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IPublicadorDeEventos _eventos = Substitute.For<IPublicadorDeEventos>();
        private readonly ILiberacaoRepositorio _liberacoes = Substitute.For<ILiberacaoRepositorio>();

        public LiberarDepoisHandlerE7bTests()
        {
            var pessoa = Id(PessoaEntity.Criar("sub-9", "Beto", "b@x.com", T0), 3);
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(AppPublica);
            _pessoas.ObterPorSubAsync("sub-9", Arg.Any<CancellationToken>()).Returns(pessoa);
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _controle.LiberarDepoisAsync(Arg.Any<string>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            Entrar(false, PapelAplicacao.AprovadorNegocio);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
        {
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));
            _usuario.EhMor.Returns(mor);
        }

        private Task<Result<FatiaLiberadaDepoisDto>> Liberar(Guid? app = null, string? motivo = null)
            => new LiberarDepoisHandler(_autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos, _liberacoes)
                .Handle(new LiberarDepoisCommand(app ?? AppPublica, " b3 ", motivo), Ct);

        private LiberacaoDaFatiaEntity ComEntrega(EstadoLiberacao estadoFinal)
        {
            var lib = Id(LiberacaoDaFatiaEntity.Criar(AppId, 20, "B3", false, T0), 1);
            lib.LiberarDepois("sub-9", "Beto", T0).IsSuccess.Should().BeTrue();
            if (estadoFinal == EstadoLiberacao.Liberada)
                lib.MarcarLiberada(T0).IsSuccess.Should().BeTrue();
            return lib;
        }

        [Theory, DisplayName("3: Aprovador de negócio ou MOR liberam depois: o controle roda na transação com o código normalizado e o estado vem do controle")]
        [InlineData(PapelAplicacao.AprovadorNegocio, false)]
        [InlineData(PapelAplicacao.Membro, true)]
        public async Task Libera(PapelAplicacao papel, bool mor)
        {
            Entrar(mor, mor ? [] : [papel]);
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(ComEntrega(EstadoLiberacao.Liberando));

            var r = await Liberar(motivo: "motivo qualquer");

            r.IsSuccess.Should().BeTrue();
            (r.Value.CodigoFatia, r.Value.Estado).Should().Be(("B3", "liberando"));
            await _controle.Received(1).LiberarDepoisAsync("B3",
                Arg.Is<ContextoDaLiberacao>(c => c.AplicacaoId == AppId && c.PessoaId == 3 && c.Sub == "sub-9" && c.EhMor == mor && c.MotivoAutoaprovacao == "motivo qualquer"), Arg.Any<CancellationToken>());
            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("19: Fatia liberada na chamada devolve estado liberada")]
        public async Task LiberadaNaChamada()
        {
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(ComEntrega(EstadoLiberacao.Liberada));

            var r = await Liberar();

            r.Value.Estado.Should().Be("liberada");
        }

        [Fact, DisplayName("3: Aplicação inexistente e pessoa sem papel respondem o mesmo 404")]
        public async Task NaoEncontradaESemPapel()
        {
            var inexistente = await Liberar(Guid.NewGuid());
            Entrar(false);
            var semPapel = await Liberar();

            inexistente.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
            semPapel.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
        }

        [Theory, DisplayName("3: Publicador, Membro e Aprovador técnico não liberam: 403")]
        [InlineData(PapelAplicacao.Publicador)]
        [InlineData(PapelAplicacao.Membro)]
        [InlineData(PapelAplicacao.AprovadorTecnico)]
        public async Task SemPermissao(PapelAplicacao papel)
        {
            Entrar(false, papel);

            var r = await Liberar();

            r.Errors[0].Should().Be(AutorizacaoAplicacao.PapelInsuficiente);
            await _controle.DidNotReceiveWithAnyArgs().LiberarDepoisAsync(default!, default!, default);
        }

        [Fact, DisplayName("6: a recusa do controle desfaz a transação e não publica evento")]
        public async Task RecusaDesfaz()
        {
            var erro = new Erro("liberacao.fatia-nao-aguarda", "x", TipoErro.Conflict);
            _controle.LiberarDepoisAsync(Arg.Any<string>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>()).Returns(Result.Falha(erro));

            var r = await Liberar();

            r.Errors[0].Should().Be(erro);
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
            _uow.Received(1).DescartarRastreamento();
            await _eventos.DidNotReceiveWithAnyArgs().PublicarAsync(default(EventoDeTempoReal)!, default);
        }

        [Theory, DisplayName("duas chamadas simultâneas sobre a mesma Fatia: a perdedora recebe 409 liberacao.conflito, nunca 500")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CorridaViraConflito(bool concorrencia)
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw (concorrencia ? new ConcorrenciaOtimistaException() : new ViolacaoDeUnicidadeException("ix")));

            var r = await Liberar();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.conflito", TipoErro.Conflict));
            await _uow.Received(1).RollbackAsync();
        }
    }
}
