using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E8.3 (critérios 2 e 3): a issue "Limpeza da Fatia <código>" no workspace. Procura aberta pelo título antes de criar (reenvio idempotente);
    // só cria a issue: nada de spec, linha no mapa ou branch.
    [Trait("Fatia", "E8")]
    public class PedidoDeLimpezaE8Tests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly DestinoDaLimpeza _destino = new("g/valuto", 10, "g/valuto/ws", ["Spec: /g/valuto/ws/-/blob/main/specs/x.md", "MR: g/valuto/api!7"]);

        public PedidoDeLimpezaE8Tests()
        {
            _gitlab.ListarIssuesAsync("g/valuto", 10, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([]));
            _gitlab.CriarIssueAsync("g/valuto", 10, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Sucesso(55));
        }

        private Task<Result<long>> Pedir() => new PedidoDeLimpeza(_gitlab).PedirAsync(_destino, "B3", "Fatia substituída por outra abordagem", "Beto", Ct);

        [Fact, DisplayName("2: cria a issue no workspace com o título, o rótulo ready-for-human, o motivo, quem excluiu, os links e a instrução do /fatia")]
        public async Task Cria()
        {
            var r = await Pedir();

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(55);
            await _gitlab.Received(1).CriarIssueAsync("g/valuto", 10, "Limpeza da Fatia B3",
                Arg.Is<string>(d => d.Contains("Fatia substituída por outra abordagem") && d.Contains("Beto")
                    && d.Contains("specs/x.md") && d.Contains("g/valuto/api!7") && d.Contains("/fatia B3-L")),
                Arg.Is<IReadOnlyList<string>>(l => l.Count == 1 && l[0] == "ready-for-human"), Arg.Any<CancellationToken>());
        }

        [Fact, DisplayName("2: o nome de quem excluiu não injeta markdown nem quebra de linha; o motivo com CRLF fica todo citado")]
        public async Task DescricaoSegura()
        {
            string? descricao = null;
            _gitlab.CriarIssueAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Do<string>(d => descricao = d), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                .Returns(Result<long>.Sucesso(55));

            await new PedidoDeLimpeza(_gitlab).PedirAsync(_destino, "B3", "linha um\r\n# linha dois\rlinha tres", "Beto`\r\n## Titulo falso", Ct);

            descricao.Should().NotBeNull();
            descricao!.Should().NotContain("\r");
            descricao.Split('\n').Should().NotContain(l => l.StartsWith("## Titulo"));
            descricao.Should().Contain("por `Beto ## Titulo falso`");
            descricao.Should().Contain("> linha um\n> # linha dois\n> linha tres");
        }

        [Fact, DisplayName("3: já existe issue aberta com o título: devolve a existente e não cria outra")]
        public async Task JaExiste()
        {
            _gitlab.ListarIssuesAsync("g/valuto", 10, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(
            [
                new IssueGitLabDto(3, "Outra coisa", "opened", []),
                new IssueGitLabDto(41, "Limpeza da Fatia B3", "opened", ["ready-for-human"])
            ]));

            var r = await Pedir();

            r.Value.Should().Be(41);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarIssueAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("3: issue com o título já fechada não conta: cria uma nova")]
        public async Task FechadaNaoConta()
        {
            _gitlab.ListarIssuesAsync("g/valuto", 10, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(
                [new IssueGitLabDto(41, "Limpeza da Fatia B3", "closed", [])]));

            var r = await Pedir();

            r.Value.Should().Be(55);
        }

        [Fact, DisplayName("3: GitLab fora ao procurar: falha sem criar (para não duplicar)")]
        public async Task ListarFalha()
        {
            var erro = new Erro("gitlab.indisponivel", "x", TipoErro.Failure);
            _gitlab.ListarIssuesAsync("g/valuto", 10, Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Falha(erro));

            var r = await Pedir();

            r.Errors[0].Should().Be(erro);
            await _gitlab.DidNotReceiveWithAnyArgs().CriarIssueAsync(default!, default, default!, default!, default!, default);
        }

        [Fact, DisplayName("3: GitLab fora ao criar: devolve o erro")]
        public async Task CriarFalha()
        {
            var erro = new Erro("gitlab.sem-permissao", "x", TipoErro.Failure);
            _gitlab.CriarIssueAsync(default!, default, default!, default!, default!, default).ReturnsForAnyArgs(Result<long>.Falha(erro));

            var r = await Pedir();

            r.Errors[0].Should().Be(erro);
        }

        [Fact, DisplayName("2: o destino sai do Painel: workspace, link da spec e das MRs da Fatia")]
        public void DestinoDaFatia()
        {
            var app = new AplicacaoNoPainel(Guid.NewGuid(), "Valuto", "VAL", "g/valuto", 10, "g/valuto/ws",
                [new ProjetoNoPainel(RepositorioFatia.Api, 20, "g/valuto/api", 71)]);
            var fatia = new FatiaLida("B3", "Titulo", "—", true, [RepositorioFatia.Api], "alto", true, "specs/x.md", 7,
                new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false,
                new DetalheDaFatia(null, null, [], [], [new MrDaGaveta(RepositorioFatia.Api, 7, "B3 — x", "opened", "feature/b3", null)]));

            var d = DestinoDaLimpeza.De(app, fatia)!;

            (d.GrupoCaminho, d.WorkspaceId, d.WorkspaceCaminho).Should().Be(("g/valuto", 10L, "g/valuto/ws"));
            d.Links.Should().Contain(l => l.Contains("/g/valuto/ws/-/blob/main/specs/x.md")).And.Contain(l => l.Contains("g/valuto/api!7"));
            d.LinkDaIssue(55).Should().Be("/g/valuto/ws/-/issues/55");
        }

        [Fact, DisplayName("2: Aplicação sem workspace: sem destino (nada a criar)")]
        public void SemWorkspace()
        {
            var app = new AplicacaoNoPainel(Guid.NewGuid(), "Valuto", "VAL", "g/valuto", null, null, []);

            DestinoDaLimpeza.De(app, null).Should().BeNull();
        }
    }
}
