using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Tests.Aplicacoes
{
    // X2: a regra "Projeto da própria Esteira" tem uma fonte só (a expressão), usada pela propriedade e pela consulta do painel (SQL).
    [Trait("Fatia", "X2")]
    public sealed class ProjetoDaPropriaEsteiraX2Tests
    {
        [Theory, DisplayName("A expressão e a propriedade DaPropriaEsteira concordam, pelo último segmento do caminho")]
        [InlineData("esteira-api", true)]
        [InlineData("esteira-frontend", true)]
        [InlineData("grupo/esteira-api", true)]
        [InlineData("grupo/sub/esteira-frontend", true)]
        [InlineData("grupo/minha-esteira-api", false)]
        [InlineData("grupo/esteira-api-x", false)]
        [InlineData("grupo/api", false)]
        public void Concordam(string caminho, bool esperado)
        {
            var projeto = ProjetoEntity.Criar(1, 1, caminho, "p", Stack.Dotnet);

            projeto.DaPropriaEsteira.Should().Be(esperado);
            ProjetoEntity.EhDaPropriaEsteira.Compile()(projeto).Should().Be(esperado);
        }
    }
}
