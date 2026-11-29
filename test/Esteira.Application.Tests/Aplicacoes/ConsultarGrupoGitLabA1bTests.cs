using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Aplicacoes.Queries.ConsultarGrupoGitLab;
using Esteira.Application.Aplicacoes.Queries.ObterPermissoesGlobais;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Aplicacoes
{
    // A1b.4, critérios 8, 9 e 11: consulta do grupo (sem gravar) e podeVer em /permissoes.
    [Trait("Fatia", "A1b")]
    public class ConsultarGrupoGitLabA1bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly IAutorizacaoAplicacao _autorizacao = Substitute.For<IAutorizacaoAplicacao>();
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IAplicacaoRepositorio _repo = Substitute.For<IAplicacaoRepositorio>();

        public ConsultarGrupoGitLabA1bTests()
        {
            _autorizacao.PodeCriar().Returns(true);
            _gitlab.ObterGrupoAsync("valuto/sub", Arg.Any<CancellationToken>())
                .Returns(Result<GrupoGitLabDto>.Sucesso(new GrupoGitLabDto(42, "valuto/sub", "Valuto Sub")));
        }

        private Task<Result<GrupoGitLabConsultadoDto>> Executar(string caminho = " valuto/sub ")
            => new ConsultarGrupoGitLabHandler(_autorizacao, _gitlab, _repo).Handle(new ConsultarGrupoGitLabQuery(caminho), Ct);

        [Fact, DisplayName("8: grupo que o bot enxerga devolve caminho, nome e jaVinculado falso, sem gravar")]
        public async Task Encontrado()
        {
            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(new GrupoGitLabConsultadoDto("valuto/sub", "Valuto Sub", false));
            _repo.ReceivedCalls().Select(c => c.GetMethodInfo().Name).Should().OnlyContain(n => n == nameof(IAplicacaoRepositorio.GrupoVinculadoAsync));
        }

        [Fact, DisplayName("8: grupo já pertencente a uma Aplicação é sucesso com jaVinculado verdadeiro")]
        public async Task JaVinculado()
        {
            _repo.GrupoVinculadoAsync(42, Arg.Any<CancellationToken>()).Returns(true);

            var r = await Executar();

            r.IsSuccess.Should().BeTrue();
            r.Value.JaVinculado.Should().BeTrue();
        }

        [Theory, DisplayName("9: erro do GitLab (inexistente, bot sem token, indisponível) é repassado")]
        [InlineData("gitlab.grupo-nao-encontrado")]
        [InlineData("gitlab.bot-nao-configurado")]
        [InlineData("gitlab.indisponivel")]
        public async Task ErroDoGitLab(string codigo)
        {
            _gitlab.ObterGrupoAsync("x", Arg.Any<CancellationToken>())
                .Returns(Result<GrupoGitLabDto>.Falha(new Erro(codigo, "m", TipoErro.Failure)));

            var r = await Executar("x");

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be(codigo);
            await _repo.DidNotReceiveWithAnyArgs().GrupoVinculadoAsync(default, default);
        }

        [Fact, DisplayName("9: quem não é MOR recebe acesso.papel-insuficiente e o GitLab nem é consultado")]
        public async Task NaoMor()
        {
            _autorizacao.PodeCriar().Returns(false);

            var r = await Executar();

            r.IsSuccess.Should().BeFalse();
            r.Errors.Single().Code.Should().Be("acesso.papel-insuficiente");
            await _gitlab.DidNotReceiveWithAnyArgs().ObterGrupoAsync(default!, default);
        }

        [Fact, DisplayName("9: caminho vazio é recusado pelo validador com aplicacao.grupo-obrigatorio")]
        public void CaminhoVazio()
        {
            var r = new ConsultarGrupoGitLabValidator().Validate(new ConsultarGrupoGitLabQuery("  "));

            r.Errors.Should().ContainSingle().Which.ErrorCode.Should().Be("aplicacao.grupo-obrigatorio");
        }

        // Critério 11: Globais com podeVer.
        private ObterPermissoesGlobaisHandler Globais(bool mor, bool temPapel)
        {
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-1");
            usuario.EhMor.Returns(mor);
            var query = Substitute.For<IAcessoAplicacaoQuery>();
            query.TemAlgumPapelAsync("sub-1", Arg.Any<CancellationToken>()).Returns(temPapel);
            return new ObterPermissoesGlobaisHandler(new AutorizacaoAplicacao(usuario, query));
        }

        [Theory, DisplayName("11: podeVer é verdadeiro para MOR ou para quem tem papel, falso para quem não tem nenhum")]
        [InlineData(true, false, true, true)]
        [InlineData(false, true, false, true)]
        [InlineData(false, false, false, false)]
        public async Task PodeVer(bool mor, bool temPapel, bool podeCriar, bool podeVer)
        {
            var r = await Globais(mor, temPapel).Handle(new ObterPermissoesGlobaisQuery(), Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(new PermissoesGlobaisAplicacao(podeCriar, podeVer));
        }
    }
}
