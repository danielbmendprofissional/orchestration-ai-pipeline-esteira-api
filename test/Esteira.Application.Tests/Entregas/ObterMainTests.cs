using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas
{
    public class ObterMainTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly Guid ApiId = Guid.NewGuid();

        private readonly IPainelAplicacaoQuery _apps = Substitute.For<IPainelAplicacaoQuery>();
        private readonly IAberturaQuery _abertura = Substitute.For<IAberturaQuery>();
        private readonly IAcessoAplicacaoQuery _acesso = Substitute.For<IAcessoAplicacaoQuery>();
        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IUsuarioAtual _usuario = Substitute.For<IUsuarioAtual>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();

        private readonly AplicacaoNoPainel _app = new(
            Guid.NewGuid(), "Alfa", "ALF", "g", 10, "g/alfa-workspace", [new ProjetoNoPainel(RepositorioFatia.Api, 1, "g/alfa-api")]);

        public ObterMainTests()
        {
            _usuario.Id.Returns("sub-1");
            _apps.ListarVisiveisAsync("sub-1", false, Arg.Any<CancellationToken>()).Returns([_app]);
            _acesso.ResolverIdAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(7);
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, [PapelAplicacao.Membro]));
            _abertura.ListarProjetosAsync(_app.Id, Arg.Any<CancellationToken>()).Returns(
                [new ProjetoDaAbertura(ApiId, "alfa-api", RepositorioFatia.Api, [], [], ProjetoGitLabId: 1, Grupo: "g")]);
        }

        private void Pipeline(Result<PipelineGitLabDto?> resposta)
            => _gitlab.ObterUltimaPipelineAsync("g", 1, "main", Arg.Any<CancellationToken>()).Returns(resposta);

        private Task<Result<IReadOnlyList<MainDoProjetoDto>>> Obter()
            => new ObterMainHandler(_apps, _abertura, _acesso, _autorizacao, _usuario, _gitlab, new LinksDoGitLab("https://gitlab.test"))
                .Handle(new ObterMainQuery(_app.Id), Ct);

        [Theory]
        [InlineData("success", "verde")]
        [InlineData("running", "rodando")]
        [InlineData("pending", "rodando")]
        [InlineData("manual", "manual")]
        [InlineData("failed", "falhou")]
        [InlineData("canceled", "falhou")]
        public async Task Devolve_o_estado_da_pipeline_mais_recente_com_o_link(string status, string esperado)
        {
            Pipeline(Result<PipelineGitLabDto?>.Sucesso(new PipelineGitLabDto(99, status)));

            var item = (await Obter()).Value.Single();

            (item.ProjetoId, item.Repositorio, item.Estado, item.Link)
                .Should().Be((ApiId, "api", esperado, "https://gitlab.test/g/alfa-api/-/pipelines/99"));
        }

        [Fact]
        public async Task Sem_pipeline_ou_com_o_GitLab_fora_nao_inventa_link()
        {
            Pipeline(Result<PipelineGitLabDto?>.Sucesso(null));
            var sem = (await Obter()).Value.Single();
            (sem.Estado, sem.Link).Should().Be(("sem-pipeline", null));

            Pipeline(Result<PipelineGitLabDto?>.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));
            (await Obter()).Value.Single().Estado.Should().Be("indisponivel");
        }

        [Fact]
        public async Task Sem_papel_na_Aplicacao_responde_nao_encontrada_e_nao_le_o_GitLab()
        {
            _autorizacao.ObterAcessoAsync(7, Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(false, []));

            (await Obter()).IsSuccess.Should().BeFalse();
            await _gitlab.DidNotReceiveWithAnyArgs().ObterUltimaPipelineAsync(default!, default, default!, default);
        }
    }
}
