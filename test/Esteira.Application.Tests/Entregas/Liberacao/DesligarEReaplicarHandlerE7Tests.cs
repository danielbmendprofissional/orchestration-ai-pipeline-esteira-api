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
    // E7.4 (critérios 14 a 16): os comandos Desligar e Reaplicar o flag da Fatia. Papel (Aprovador de negócio, Publicador ou MOR), 404/403, transação,
    // recusa do controle e a corrida virando 409, nunca 500.
    [Trait("Fatia", "E7")]
    public class DesligarEReaplicarHandlerE7Tests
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

        public DesligarEReaplicarHandlerE7Tests()
        {
            var pessoa = Id(PessoaEntity.Criar("sub-9", "Beto", "b@x.com", T0), 3);
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            _acesso.ObterPublicIdAsync(AppId, Arg.Any<CancellationToken>()).Returns(AppPublica);
            _pessoas.ObterPorSubAsync("sub-9", Arg.Any<CancellationToken>()).Returns(pessoa);
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _controle.DesligarAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            _controle.ReaplicarAsync(Arg.Any<string>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            Entrar(false, PapelAplicacao.AprovadorNegocio);
        }

        private static T Id<T>(T entidade, long id) where T : EntityBase
        {
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(entidade, id);
            return entidade;
        }

        private void Entrar(bool mor, params PapelAplicacao[] papeis)
            => _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(mor, papeis));

        private DesligarFlagHandler Desligador() => new(_autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos, _liberacoes);

        private ReaplicarFlagHandler Reaplicador() => new(_autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos, _liberacoes);

        private Task<Result<FlagAlteradoDto>> Desligar(Guid? app = null, string? motivo = "O usuário reportou erro no pagamento")
            => Desligador().Handle(new DesligarFlagCommand(app ?? AppPublica, " b3 ", motivo), Ct);

        private Task<Result<FlagAlteradoDto>> Reaplicar(Guid? app = null)
            => Reaplicador().Handle(new ReaplicarFlagCommand(app ?? AppPublica, " b3 "), Ct);

        [Theory, DisplayName("14: Aprovador de negócio, Publicador ou MOR desligam: o controle roda na transação com o código normalizado e o motivo")]
        [InlineData(PapelAplicacao.AprovadorNegocio, false)]
        [InlineData(PapelAplicacao.Publicador, false)]
        [InlineData(PapelAplicacao.Membro, true)]
        public async Task Desliga(PapelAplicacao papel, bool mor)
        {
            Entrar(mor, mor ? [] : [papel]);
            _usuario.EhMor.Returns(mor);

            var r = await Desligar();

            r.IsSuccess.Should().BeTrue();
            (r.Value.AplicacaoId, r.Value.CodigoFatia).Should().Be((AppPublica, "B3"));
            await _controle.Received(1).DesligarAsync("B3", "O usuário reportou erro no pagamento",
                Arg.Is<ContextoDaLiberacao>(c => c.AplicacaoId == AppId && c.PessoaId == 3 && c.Sub == "sub-9" && c.EhMor == mor), Arg.Any<CancellationToken>());
            Received.InOrder(() =>
            {
                _uow.BeginTransactionAsync();
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
        }

        [Theory, DisplayName("16: Aprovador de negócio ou Publicador reaplicam: o controle roda na transação")]
        [InlineData(PapelAplicacao.AprovadorNegocio)]
        [InlineData(PapelAplicacao.Publicador)]
        public async Task Reaplica(PapelAplicacao papel)
        {
            Entrar(false, papel);

            var r = await Reaplicar();

            r.IsSuccess.Should().BeTrue();
            await _controle.Received(1).ReaplicarAsync("B3", Arg.Is<ContextoDaLiberacao>(c => c.AplicacaoId == AppId && c.PessoaId == 3), Arg.Any<CancellationToken>());
            await _uow.Received(1).CommitAsync();
        }

        [Fact, DisplayName("14: Aplicação inexistente e pessoa sem papel respondem o mesmo 404")]
        public async Task NaoEncontradaESemPapel()
        {
            var inexistente = await Desligar(Guid.NewGuid());
            Entrar(false);
            var semPapel = await Desligar();
            var semPapelReaplicar = await Reaplicar();

            inexistente.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
            semPapel.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
            semPapelReaplicar.Errors[0].Should().Be(AutorizacaoAplicacao.NaoEncontrada);
        }

        [Theory, DisplayName("14: Membro e Aprovador técnico não desligam nem reaplicam: 403")]
        [InlineData(PapelAplicacao.Membro)]
        [InlineData(PapelAplicacao.AprovadorTecnico)]
        public async Task SemPermissao(PapelAplicacao papel)
        {
            Entrar(false, papel);

            var desligar = await Desligar();
            var reaplicar = await Reaplicar();

            desligar.Errors[0].Should().Be(AutorizacaoAplicacao.PapelInsuficiente);
            reaplicar.Errors[0].Should().Be(AutorizacaoAplicacao.PapelInsuficiente);
            await _controle.DidNotReceiveWithAnyArgs().DesligarAsync(default!, default, default!, default);
            await _controle.DidNotReceiveWithAnyArgs().ReaplicarAsync(default!, default!, default);
        }

        [Fact, DisplayName("14: a recusa do controle (409 flag.nao-esta-ligada) desfaz a transação")]
        public async Task RecusaDesfaz()
        {
            var erro = new Erro("flag.nao-esta-ligada", "x", TipoErro.Conflict);
            _controle.DesligarAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>()).Returns(Result.Falha(erro));

            var r = await Desligar();

            r.Errors[0].Should().Be(erro);
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
            _uow.Received(1).DescartarRastreamento();
        }

        [Theory, DisplayName("14 e 16: duas chamadas simultâneas sobre o mesmo flag: a perdedora recebe 409 liberacao.conflito, nunca 500")]
        [InlineData(true, true)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(false, false)]
        public async Task CorridaViraConflito(bool concorrencia, bool desligar)
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw (concorrencia ? new ConcorrenciaOtimistaException() : new ViolacaoDeUnicidadeException("ix")));

            var r = desligar ? await Desligar() : await Reaplicar();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("liberacao.conflito", TipoErro.Conflict));
            await _uow.Received(1).RollbackAsync();
        }
    }
}
