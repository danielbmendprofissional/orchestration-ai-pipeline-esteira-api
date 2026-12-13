using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Notas;

namespace Esteira.Application.Tests.Entregas.Notas
{
    // E5.2 (critério 1): o texto da Nota é o primeiro parágrafo da seção `## Ideia` da spec.
    [Trait("Fatia", "E5")]
    public class LeitorDaIdeiaE5Tests
    {
        [Fact, DisplayName("1: devolve só o primeiro parágrafo da Ideia, com as linhas unidas")]
        public void PrimeiroParagrafo()
        {
            var spec = "# 08 — Notas\n\nrisco: alto\n\n## Contexto necessário\n- algo\n\n## Ideia\nO aprovador precisa ler\no que mudou.\n\nSegundo parágrafo que não entra.\n\n## Dados\ntabela\n";

            LeitorDaIdeia.PrimeiroParagrafo(spec).Should().Be("O aprovador precisa ler o que mudou.");
        }

        [Fact, DisplayName("1: pula linhas em branco e comentários antes do parágrafo; aceita CRLF")]
        public void PulaBrancosEComentarios()
        {
            var spec = "# T\r\n\r\n## Ideia\r\n\r\n<!-- nota do autor -->\r\n\r\nTexto da ideia.\r\n\r\nOutro.\r\n";

            LeitorDaIdeia.PrimeiroParagrafo(spec).Should().Be("Texto da ideia.");
        }

        [Theory, DisplayName("1: sem seção Ideia, com Ideia vazia ou sem spec devolve nulo")]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("# T\n\n## Dados\ncoisa\n")]
        [InlineData("# T\n\n## Ideia\n\n## Dados\ncoisa\n")]
        public void SemIdeia(string? spec) => LeitorDaIdeia.PrimeiroParagrafo(spec).Should().BeNull();

        [Fact, DisplayName("1: parágrafo acima de 4000 caracteres é cortado no limite do texto da Nota")]
        public void CortaNoLimite()
        {
            var spec = "## Ideia\n" + new string('a', 5000) + "\n";

            LeitorDaIdeia.PrimeiroParagrafo(spec)!.Length.Should().Be(4000);
        }
    }
}
