using AwesomeAssertions;
using Esteira.Api.Erros;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Integration.Tests.Http
{
    // P1.5: `painel.atualizacao-recente` é 429.
    [Trait("Fatia", "P1")]
    public class MapaStatusErroTests
    {
        [Fact]
        public void TooManyRequests_vira_429() => MapaStatusErro.De(TipoErro.TooManyRequests).Should().Be(429);

        [Fact]
        [Trait("Fatia", "B4")]
        public void Unavailable_vira_503() => MapaStatusErro.De(TipoErro.Unavailable).Should().Be(503);
    }
}
