using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Tests.Aplicacoes
{
    // X6.4, critério 12: a comparação é ordinal; caractere ignorável pela cultura muda o caminho.
    [Trait("Fatia", "X6")]
    public sealed class ProjetoDaPropriaEsteiraX6Tests
    {
        [Theory(DisplayName = "Critério 12: o nome do repositório é comparado de forma ordinal, em memória")]
        [InlineData("grupo/esteira-api", true)]
        [InlineData("grupo/esteira-frontend", true)]
        [InlineData("\U0001F600/esteira-api", true)]
        [InlineData("grupo/esteira-api\u00AD", false)]
        [InlineData("grupo/esteira-api\u200B", false)]
        [InlineData("grupo/\u00ADesteira-api", false)]
        [InlineData("grupo/esteira-frontend\u200B", false)]
        [InlineData("grupo/esteira\u00AD-frontend", false)]
        [InlineData("esteira-api\u200B", false)]
        public void Ordinal(string caminho, bool esperado)
            => ProjetoEntity.Criar(1, 1, caminho, "p", Stack.Dotnet).DaPropriaEsteira.Should().Be(esperado);
    }
}
