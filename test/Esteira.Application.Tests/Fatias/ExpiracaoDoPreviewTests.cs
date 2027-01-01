using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;
using NSubstitute;

namespace Esteira.Application.Tests.Fatias
{
    public class ExpiracaoDoPreviewTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();
        private readonly IOpcoesDaOrquestracao _opcoes = Substitute.For<IOpcoesDaOrquestracao>();

        private Task<DateTimeOffset?> Ler(string? conteudo)
        {
            _opcoes.RepositorioDeDeploy.Returns("g/deploy");
            _opcoes.BranchDeDeploy.Returns("main");
            _gitlab.ObterArquivoDoRepositorioAsync("g/loja", "g/deploy", "previews/loja/web/b9/expira-em", "main", Arg.Any<CancellationToken>())
                .Returns(Result<string?>.Sucesso(conteudo));
            return new ExpiracaoDoPreview(_gitlab, _opcoes).LerAsync("g/loja", "g/loja/loja-web", "B9", Ct);
        }

        [Fact]
        public async Task Le_o_expira_em_do_preview_no_repositorio_de_deploy()
            => (await Ler("1800000000\n")).Should().Be(DateTimeOffset.FromUnixTimeSeconds(1800000000));

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("amanha")]
        [InlineData("999999999999999999")]
        public async Task Sem_arquivo_ou_com_conteudo_invalido_fica_sem_data(string? conteudo)
            => (await Ler(conteudo)).Should().BeNull();
    }
}
