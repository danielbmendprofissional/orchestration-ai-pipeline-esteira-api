using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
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
    // E8.2: o ramo da Fatia Pronta no comando Excluir da E7b. Releitura antes da transação, grava na transação, corrida vira 409, E8 desligada = E7b.
    [Trait("Fatia", "E8")]
    public class ExcluirFatiaProntaHandlerE8Tests
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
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
        private readonly IFatiaProntaParaExcluir _pronta = Substitute.For<IFatiaProntaParaExcluir>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();

        public ExcluirFatiaProntaHandlerE8Tests()
        {
            var pessoa = PessoaEntity.Criar("sub-9", "Beto", "b@x.com", T0);
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(pessoa, 3L);
            _acesso.ResolverIdAsync(AppPublica, Arg.Any<CancellationToken>()).Returns(AppId);
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.AprovadorNegocio]));
            _pessoas.ObterPorSubAsync("sub-9", Arg.Any<CancellationToken>()).Returns(pessoa);
            _usuario.Id.Returns("sub-9");
            _usuario.Nome.Returns("Beto");
            _opcoes.E8Ligada.Returns(true);
            _pronta.LerAsync(AppPublica, "B3", Arg.Any<CancellationToken>()).Returns(Result<FatiaProntaLida>.Sucesso(new FatiaProntaLida("B3", true)));
            _controle.ExcluirProntaAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Sucesso());
            _controle.ExcluirAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(new Erro("liberacao.fatia-nao-aguarda", "x", TipoErro.Conflict)));
        }

        private Task<Result<FatiaExcluidaDto>> Excluir(string? motivo = "Fatia substituída por outra abordagem")
            => new ExcluirFatiaHandler(_autorizacao, _pessoas, _controle, _uow, _usuario, _acesso, _eventos, _liberacoes, null, _opcoes, _pronta)
                .Handle(new ExcluirFatiaCommand(AppPublica, " b3 ", motivo), Ct);

        [Fact, DisplayName("1: Pronta com E8 ligada: relê antes da transação, grava na transação e devolve 200 excluida com SemFlag")]
        public async Task Exclui()
        {
            var r = await Excluir();

            r.IsSuccess.Should().BeTrue();
            (r.Value.CodigoFatia, r.Value.Estado, r.Value.SemFlag).Should().Be(("B3", "excluida", true));
            await _controle.Received(1).ExcluirProntaAsync("B3", true, "Fatia substituída por outra abordagem",
                Arg.Is<ContextoDaLiberacao>(c => c.AplicacaoId == AppId && c.PessoaId == 3), Arg.Any<CancellationToken>());
            await _controle.DidNotReceiveWithAnyArgs().ExcluirAsync(default!, default, default!, default);
            Received.InOrder(() =>
            {
                _pronta.LerAsync(AppPublica, "B3", Arg.Any<CancellationToken>());
                _uow.BeginTransactionAsync();
                _uow.SaveChangesAsync();
                _uow.CommitAsync();
            });
        }

        [Fact, DisplayName("1: Fatia que tem LiberacaoDaFatia (aguardando) segue o caminho da E7b, mesmo com E8 ligada")]
        public async Task AguardandoSegueE7b()
        {
            _liberacoes.ObterAsync(AppId, "B3", Arg.Any<CancellationToken>()).Returns(LiberacaoDaFatiaEntity.Criar(AppId, 20, "B3", false, T0));

            await Excluir();

            await _controle.Received(1).ExcluirAsync("B3", Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>());
            await _pronta.DidNotReceiveWithAnyArgs().LerAsync(default, default!, default);
        }

        [Fact, DisplayName("11: com E8 desligada a Pronta responde como na E7b (liberacao.fatia-nao-aguarda), sem reler o GitLab")]
        public async Task E8Desligada()
        {
            _opcoes.E8Ligada.Returns(false);

            var r = await Excluir();

            r.Errors[0].Code.Should().Be("liberacao.fatia-nao-aguarda");
            await _pronta.DidNotReceiveWithAnyArgs().LerAsync(default, default!, default);
            await _controle.DidNotReceiveWithAnyArgs().ExcluirProntaAsync(default!, default, default, default!, default);
        }

        [Fact, DisplayName("7: GitLab fora na releitura: recusa sem abrir transação nem gravar")]
        public async Task GitLabFora()
        {
            var erro = new Erro("gitlab.indisponivel", "x", TipoErro.Failure);
            _pronta.LerAsync(AppPublica, "B3", Arg.Any<CancellationToken>()).Returns(Result<FatiaProntaLida>.Falha(erro));

            var r = await Excluir();

            r.Errors[0].Should().Be(erro);
            await _uow.DidNotReceive().BeginTransactionAsync();
            await _controle.DidNotReceiveWithAnyArgs().ExcluirProntaAsync(default!, default, default, default!, default);
        }

        [Fact, DisplayName("5/6: recusa do controle (motivo, já excluída) desfaz a transação")]
        public async Task RecusaDesfaz()
        {
            var erro = new Erro("exclusao.motivo-invalido", "x", TipoErro.Validation);
            _controle.ExcluirProntaAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<string?>(), Arg.Any<ContextoDaLiberacao>(), Arg.Any<CancellationToken>())
                .Returns(Result.Falha(erro));

            var r = await Excluir(null);

            r.Errors[0].Should().Be(erro);
            await _uow.Received(1).RollbackAsync();
            await _uow.DidNotReceive().CommitAsync();
        }

        [Theory, DisplayName("5: corrida no banco vira 409 exclusao.conflito, nunca 500")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CorridaViraConflito(bool concorrencia)
        {
            _uow.SaveChangesAsync().Returns<Task<int>>(_ => throw (concorrencia ? new ConcorrenciaOtimistaException() : new ViolacaoDeUnicidadeException("ix")));

            var r = await Excluir();

            (r.Errors[0].Code, r.Errors[0].Type).Should().Be(("exclusao.conflito", TipoErro.Conflict));
            await _uow.Received(1).RollbackAsync();
        }

        [Fact, DisplayName("6: sem o papel o 403 sai antes de reler o GitLab")]
        public async Task SemPapel()
        {
            _autorizacao.ObterAcessoAsync(AppId, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));

            var r = await Excluir();

            r.Errors[0].Should().Be(AutorizacaoAplicacao.PapelInsuficiente);
            await _pronta.DidNotReceiveWithAnyArgs().LerAsync(default, default!, default);
        }
    }
}
