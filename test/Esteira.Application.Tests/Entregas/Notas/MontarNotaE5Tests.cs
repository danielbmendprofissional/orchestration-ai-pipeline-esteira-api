using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.3 (critério 11): o regerador de uma Nota reaproveita a montagem do GeradorDeNotas (título do mapa, Ideia da spec) sem gravar nada.
    [Trait("Fatia", "E5")]
    public class MontarNotaE5Tests
    {
        private const long AppId = 7, WorkspaceId = 77;
        private const string Grupo = "grupo";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private const string Mapa = """
            ## Mapa de fatias

            | Status | # | Fatia | Repositório | Quem executa | Depende de | Toca em |
            |---|---|---|---|---|---|---|
            | — | B2 | Result pattern — [spec](feature/base/02-result.md) · #2 | api | x | — | y |
            | — | B3 | Sessão BFF — [spec](feature/base/04-sessao.md) · #12 | api | x | — | y |
            """;

        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IAplicacaoRepositorio _aplicacoes = Substitute.For<IAplicacaoRepositorio>();
        private readonly INotasRepositorio _notas = Substitute.For<INotasRepositorio>();
        private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();

        public MontarNotaE5Tests()
        {
            var app = AplicacaoEntity.Criar("App", "APP", 1, Grupo).Value;
            typeof(EntityBase).GetProperty(nameof(EntityBase.Id), BindingFlags.Instance | BindingFlags.Public)!.SetValue(app, AppId);
            app.DefinirWorkspace(WorkspaceId, "grupo/workspace").IsSuccess.Should().BeTrue();
            _aplicacoes.ObterAsync(AppId, Arg.Any<CancellationToken>()).Returns(app);
            Arquivo("specs/README.md", Mapa);
            Arquivo("specs/feature/base/02-result.md", "# B2\n\n## Ideia\nErros viram Result.\n\n## Dados\nx\n");
            Arquivo("specs/feature/base/04-sessao.md", "# B3\n\n## Dados\nx\n");
        }

        private void Arquivo(string caminho, string? texto)
            => _gitlab.ObterArquivoAsync(Grupo, WorkspaceId, caminho, "main", Arg.Any<CancellationToken>()).Returns(Result<string?>.Sucesso(texto));

        private Task<Result<NotaMontada>> Montar(string codigo)
            => new GeradorDeNotas(_gitlab, _aplicacoes, _notas, _uow, TimeProvider.System).MontarAsync(AppId, codigo, Ct);

        [Fact, DisplayName("11: título da linha do mapa e texto = primeiro parágrafo da Ideia; nada é gravado")]
        public async Task MontaComIdeia()
        {
            var r = await Montar("b2");

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(new NotaMontada("Result pattern", "Erros viram Result."));
            await _uow.DidNotReceive().SaveChangesAsync();
            await _notas.DidNotReceiveWithAnyArgs().AdicionarAsync(default!, default);
        }

        [Fact, DisplayName("11: spec sem Ideia: o texto é o título")]
        public async Task SemIdeia()
        {
            (await Montar("B3")).Value.Should().Be(new NotaMontada("Sessão BFF", "Sessão BFF"));
        }

        [Fact, DisplayName("11: GitLab fora: notas.leitura-indisponivel (503), sem exceção")]
        public async Task GitLabFora()
        {
            _gitlab.ObterArquivoAsync(Grupo, WorkspaceId, "specs/README.md", "main", Arg.Any<CancellationToken>())
                .Returns(Result<string?>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure)));

            var r = await Montar("B2");

            r.Errors.Should().ContainSingle().Which.Should().Match<Erro>(e => e.Code == "notas.leitura-indisponivel" && e.Type == TipoErro.Unavailable);
        }

        [Fact, DisplayName("11: exceção do adaptador também vira notas.leitura-indisponivel")]
        public async Task GitLabLanca()
        {
            _gitlab.ObterArquivoAsync(Grupo, WorkspaceId, "specs/README.md", "main", Arg.Any<CancellationToken>())
                .Returns<Result<string?>>(_ => throw new HttpRequestException("fora"));

            (await Montar("B2")).Errors.Should().ContainSingle().Which.Code.Should().Be("notas.leitura-indisponivel");
        }
    }
}
