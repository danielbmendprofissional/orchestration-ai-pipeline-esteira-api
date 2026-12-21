using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E8b.4 (critérios 7 a 11): o comentário semanal do bot na issue de limpeza. Só Fatia excluída COM flag, com issue aberta, passado o prazo
    // e com a linha `<código>-L` fora de `feito`; um comentário por semana ISO (marcador); falha de uma Fatia não derruba as outras.
    [Trait("Fatia", "E8b")]
    public class LembreteDeLimpezaE8bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // Segunda 2026-12-21 = semana ISO 2026-W52; segunda 2026-12-28 = 2026-W53.
        private sealed class Relogio(DateTimeOffset agora) : TimeProvider
        {
            public DateTimeOffset Agora { get; set; } = agora;

            public override DateTimeOffset GetUtcNow() => Agora;
        }

        private static readonly DateTime Hoje = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly ILiberacoesDoPainelQuery _query = Substitute.For<ILiberacoesDoPainelQuery>();
        private readonly IPainelDeFatias _painel = Substitute.For<IPainelDeFatias>();
        private readonly IOpcoesDaEntrega _opcoes = Substitute.For<IOpcoesDaEntrega>();
        private readonly Relogio _relogio = new(new DateTimeOffset(Hoje));
        private readonly Guid _appId = Guid.NewGuid();
        private readonly List<ExclusaoNoPainel> _exclusoes = [];
        private readonly List<LiberacaoNoPainel> _liberacoes = [];
        private List<FatiaLida> _mapa = [];
        private List<IssueGitLabDto> _issues = [new IssueGitLabDto(41, "Limpeza da Fatia B3", "opened", [])];
        private ITravaDoLembrete? _trava;

        public LembreteDeLimpezaE8bTests()
        {
            _opcoes.E8bLigada.Returns(true);
            _gitlab.ListarIssuesAsync("g/valuto", 10, Arg.Any<CancellationToken>()).Returns(_ => Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(_issues));
            _gitlab.ListarNotasDaIssueAsync("g/valuto", 10, Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<string>>.Sucesso([]));
            _gitlab.ComentarIssueAsync("g/valuto", 10, Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Sucesso(1));
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(_ => new ResultadoDoPainel(_appId.ToString(), SituacaoDoPainel.Ok, _mapa, DateTimeOffset.UtcNow, false, null));
            _query.ListarAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(_ => new Dictionary<Guid, IReadOnlyList<LiberacaoNoPainel>> { [_appId] = _liberacoes });
            _query.ListarExclusoesAsync(Arg.Any<IReadOnlyList<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(_ => new Dictionary<Guid, IReadOnlyList<ExclusaoNoPainel>> { [_appId] = _exclusoes });
            App(prazo: 30);
            Exclusao("B3", Hoje.AddDays(-40));
        }

        private void App(int prazo, long? workspace = 10)
            => _apps.ListarVisiveisAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>()).Returns(
                [new AplicacaoNoPainel(_appId, "Valuto", "VAL", "g/valuto", workspace, "g/valuto/ws", [], prazo)]);

        private void Exclusao(string codigo, DateTime excluidaEm, bool semFlag = false, long? issue = 41)
            => _exclusoes.Add(new ExclusaoNoPainel(codigo, semFlag, issue, excluidaEm, "Beto", "motivo"));

        private static FatiaLida LinhaL(string codigo, string status) => new(
            codigo + "-L", "Limpeza", status, true, [RepositorioFatia.Api], null, false, null, null,
            new ResultadoDeEstado(EstadoDaFatia.Planejada, null, false, false), false, LimpezaDe: codigo);

        private Task<int> Executar(ITravaDoLembrete? trava = null)
            => new LembreteDeLimpeza(_gitlab, _apps, _query, _painel, _opcoes, _relogio, NullLogger<LembreteDeLimpeza>.Instance, trava ?? _trava).ExecutarAsync(Ct);

        private Task NaoComentou() => _gitlab.DidNotReceiveWithAnyArgs().ComentarIssueAsync(default!, default, default, default!, default);

        [Fact, DisplayName("7: Fatia excluída com flag passou do prazo, issue aberta e -L fora de feito: comenta uma vez com texto e marcador da semana ISO")]
        public async Task Comenta()
        {
            _mapa = [LinhaL("B3", "—")];

            var feitos = await Executar();

            feitos.Should().Be(1);
            await _gitlab.Received(1).ComentarIssueAsync("g/valuto", 10, 41,
                Arg.Is<string>(c => c.Contains("A limpeza da Fatia `B3` está pendente há 40 dias (prazo de 30 dias).")
                    && c.Contains("/fatia B3-L") && c.Contains("<!-- esteira-limpeza:B3:2026-W52 -->")),
                Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("7: a linha -L ausente do mapa também conta como pendente")]
        public async Task ComentaSemLinhaL()
        {
            _mapa = [];

            (await Executar()).Should().Be(1);
        }

        [Fact, DisplayName("7: a semana já tem o marcador nas notas: não comenta de novo")]
        public async Task JaTemMarcador()
        {
            _gitlab.ListarNotasDaIssueAsync("g/valuto", 10, 41, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<string>>.Sucesso(["oi", "texto\n<!-- esteira-limpeza:B3:2026-W52 -->"]));

            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("7: marcador de outra semana ou de outra Fatia não vale: semana nova comenta")]
        public async Task SemanaNova()
        {
            _gitlab.ListarNotasDaIssueAsync("g/valuto", 10, 41, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<string>>.Sucesso(["<!-- esteira-limpeza:B3:2026-W51 -->", "<!-- esteira-limpeza:B4:2026-W52 -->"]));

            (await Executar()).Should().Be(1);

            _relogio.Agora = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            _gitlab.ListarNotasDaIssueAsync("g/valuto", 10, 41, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<string>>.Sucesso(["<!-- esteira-limpeza:B3:2026-W52 -->"]));
            (await Executar()).Should().Be(1);
            await _gitlab.Received(1).ComentarIssueAsync("g/valuto", 10, 41, Arg.Is<string>(c => c.Contains("esteira-limpeza:B3:2026-W53")), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("7: Liberação excluída (aguardando excluída) com flag e issue também recebe o lembrete")]
        public async Task LiberacaoExcluida()
        {
            _exclusoes.Clear();
            _liberacoes.Add(new LiberacaoNoPainel("B3", EstadoLiberacao.Excluida, false, Hoje.AddDays(-90), false, null, "Beto", "m", Guid.NewGuid(), true,
                Hoje.AddDays(-35), 41));

            (await Executar()).Should().Be(1);
        }

        [Fact, DisplayName("8: Fatia excluída sem flag não recebe comentário")]
        public async Task SemFlag()
        {
            _exclusoes.Clear();
            Exclusao("B3", Hoje.AddDays(-40), semFlag: true);

            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("8: Fatia em Aguardando liberação (não excluída) não recebe comentário")]
        public async Task Aguardando()
        {
            _exclusoes.Clear();
            _liberacoes.Add(new LiberacaoNoPainel("B3", EstadoLiberacao.Aguardando, false, Hoje.AddDays(-90), false, null, null, null, Guid.NewGuid(), true,
                null, 41));

            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("8: issue fechada ou ausente da listagem: não comenta")]
        public async Task IssueFechada()
        {
            _issues = [new IssueGitLabDto(41, "Limpeza da Fatia B3", "closed", [])];

            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("8: linha -L feito no mapa: não comenta")]
        public async Task LinhaLFeito()
        {
            _mapa = [LinhaL("B3", "feito")];

            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("8: dentro do prazo (no dia do prazo não vence): não comenta; um dia depois comenta")]
        public async Task DentroDoPrazo()
        {
            _exclusoes.Clear();
            Exclusao("B3", Hoje.AddDays(-30));

            (await Executar()).Should().Be(0);
            await NaoComentou();

            _exclusoes.Clear();
            Exclusao("B3", Hoje.AddDays(-31));
            (await Executar()).Should().Be(1);
        }

        [Fact, DisplayName("8: exclusão sem issue gravada não comenta")]
        public async Task SemIssue()
        {
            _exclusoes.Clear();
            Exclusao("B3", Hoje.AddDays(-40), issue: null);

            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("8: o lembrete nunca fecha issue, nunca cria issue e só chama listar issues, listar notas e comentar")]
        public async Task SoLeEComenta()
        {
            await Executar();

            var chamadas = _gitlab.ReceivedCalls().Select(c => c.GetMethodInfo().Name).Distinct().ToList();
            chamadas.Should().BeSubsetOf(["ListarIssuesAsync", "ListarNotasDaIssueAsync", "ComentarIssueAsync"]);
        }

        [Fact, DisplayName("9: falha ao listar notas ou comentar numa Fatia: registra, pula só ela e segue com as demais")]
        public async Task FalhaNumaFatia()
        {
            Exclusao("B4", Hoje.AddDays(-40), issue: 42);
            Exclusao("B5", Hoje.AddDays(-40), issue: 43);
            _issues = [.. _issues, new IssueGitLabDto(42, "Limpeza da Fatia B4", "opened", []), new IssueGitLabDto(43, "Limpeza da Fatia B5", "opened", [])];
            var indisponivel = new Erro("gitlab.indisponivel", "fora", TipoErro.Failure);
            _gitlab.ListarNotasDaIssueAsync("g/valuto", 10, 41, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<string>>.Falha(indisponivel));
            _gitlab.ComentarIssueAsync("g/valuto", 10, 42, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Result<long>.Falha(indisponivel));

            (await Executar()).Should().Be(1);
            await _gitlab.Received(1).ComentarIssueAsync("g/valuto", 10, 43, Arg.Any<string>(), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("9: GitLab fora ao listar as issues: pula a Aplicação, sem presumir, e não deixa a passada falhar")]
        public async Task GitLabForaPulaAplicacao()
        {
            _gitlab.ListarIssuesAsync("g/valuto", 10, Arg.Any<CancellationToken>())
                .Returns(Result<IReadOnlyList<IssueGitLabDto>>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("9: Painel fora, desatualizado ou sem workspace: pula a Aplicação, sem presumir")]
        public async Task PainelForaPulaAplicacao()
        {
            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(
                new ResultadoDoPainel(_appId.ToString(), SituacaoDoPainel.Falha, [], null, false, new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));
            (await Executar()).Should().Be(0);

            _painel.ObterAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>()).Returns(
                new ResultadoDoPainel(_appId.ToString(), SituacaoDoPainel.Ok, [], DateTimeOffset.UtcNow, true, null));
            (await Executar()).Should().Be(0);

            App(prazo: 30, workspace: null);
            (await Executar()).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("10: outra passada com a trava da Fatia: pula a Fatia, sem comentar")]
        public async Task TravaOcupada()
        {
            var trava = Substitute.For<ITravaDoLembrete>();
            trava.TentarTravarAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IAsyncDisposable?>(null));

            (await Executar(trava)).Should().Be(0);
            await NaoComentou();
        }

        [Fact, DisplayName("10: com a trava livre, comenta e solta a trava; o marcador é conferido depois de travar")]
        public async Task TravaLivre()
        {
            var solta = Substitute.For<IAsyncDisposable>();
            var trava = Substitute.For<ITravaDoLembrete>();
            trava.TentarTravarAsync(Arg.Is<string>(c => c.Contains("B3")), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IAsyncDisposable?>(solta));

            (await Executar(trava)).Should().Be(1);
            await solta.Received(1).DisposeAsync();
        }

        [Fact, DisplayName("11: com Features:E8b desligada o lembrete não faz nada")]
        public async Task FlagDesligada()
        {
            _opcoes.E8bLigada.Returns(false);

            (await Executar()).Should().Be(0);
            _gitlab.ReceivedCalls().Should().BeEmpty();
            await _apps.DidNotReceiveWithAnyArgs().ListarVisiveisAsync(default!, default, default);
        }
    }
}
