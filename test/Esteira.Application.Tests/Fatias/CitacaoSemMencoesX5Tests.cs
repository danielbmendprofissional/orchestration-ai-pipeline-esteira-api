using AwesomeAssertions;
using Esteira.Application.Fatias.Decisoes;
using Xunit;

namespace Esteira.Application.Tests.Fatias
{
    // X5, critério 9 (spec base/08): texto de pessoa postado pelo bot não menciona nem referencia.
    [Trait("Fatia", "X5")]
    public class CitacaoSemMencoesX5Tests
    {
        private const string Zero = "\u200B";

        [Fact]
        public void Citar_neutraliza_mencoes_e_referencias_no_nome_e_no_texto()
        {
            var citacao = CitacaoDoHumano.Citar("@maria", "avise @all e @grupo/sub, ver #12 e !3");

            citacao.Should().Contain($"@{Zero}maria");
            citacao.Should().Contain($"@{Zero}all").And.Contain($"@{Zero}grupo/sub");
            citacao.Should().Contain($"#{Zero}12").And.Contain($"!{Zero}3");
            citacao.Should().NotContain("@all").And.NotContain("#12").And.NotContain("!3");
        }

        [Fact]
        public void CitarTexto_neutraliza_mencoes_e_referencias()
            => CitacaoDoHumano.CitarTexto("a mando de @chefe (#1)")
                .Should().Be($"> a mando de @{Zero}chefe (#{Zero}1)");
    }
}
