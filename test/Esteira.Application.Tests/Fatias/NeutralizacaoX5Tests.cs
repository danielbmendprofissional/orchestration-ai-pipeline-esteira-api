using AwesomeAssertions;
using Esteira.Application.Fatias.Decisoes;
using Xunit;

namespace Esteira.Application.Tests.Fatias
{
    // X5, critério 9: entidade HTML não serve de desvio para a menção.
    [Trait("Fatia", "X5")]
    public class NeutralizacaoX5Tests
    {
        [Fact]
        public void Entidade_html_nao_reconstroi_mencao()
            => CitacaoDoHumano.CitarTexto("&commat;usuario &num;1")
                .Should().Be("> &amp;commat;usuario &amp;num;1");

        [Fact]
        public void Nome_solto_perde_a_mencao()
            => CitacaoDoHumano.SemMencoes("@ana #1 !2").Should().Be("@\u200Bana #\u200B1 !\u200B2");
    }
}
