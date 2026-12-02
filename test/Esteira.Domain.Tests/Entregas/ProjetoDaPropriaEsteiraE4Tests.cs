using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Domain.Tests.Entregas
{
    // E4.2 (critério 22): esteira-api e esteira-frontend (ESTEIRA_FALLBACK=true, ADR-0025) ficam fora do esquema de Entrega/Fluxo.
    [Trait("Fatia", "E4")]
    public class ProjetoDaPropriaEsteiraE4Tests
    {
        [Theory, DisplayName("22: o Projeto cujo repositório é esteira-api ou esteira-frontend é da própria Esteira")]
        [InlineData("grupo/esteira/esteira-api")]
        [InlineData("grupo/esteira/esteira-frontend")]
        [InlineData("esteira-api")]
        public void DaPropriaEsteira(string caminho)
            => ProjetoEntity.Criar(1, 100, caminho, "p", Stack.Dotnet).DaPropriaEsteira.Should().BeTrue();

        [Theory, DisplayName("22: outro Projeto, mesmo com esteira no caminho do grupo, não é da própria Esteira")]
        [InlineData("esteira/valuto-api")]
        [InlineData("valuto/api")]
        [InlineData("valuto/esteira-api-clone")]
        public void NaoEDaPropriaEsteira(string caminho)
            => ProjetoEntity.Criar(1, 100, caminho, "p", Stack.Dotnet).DaPropriaEsteira.Should().BeFalse();
    }
}
