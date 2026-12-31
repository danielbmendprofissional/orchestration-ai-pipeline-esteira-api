using System.ComponentModel;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Http;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b.7: o front gera os tipos do OpenAPI; as rotas de Exceção e do lote precisam estar descritas.
    [Trait("Fatia", "E2b")]
    public class ContratoOpenApiExcecoesTests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private async Task<JsonNode> LerAsync()
            => JsonNode.Parse(await api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;

        [Theory, DisplayName("Deve descrever no OpenAPI as rotas de Exceção e do lote")]
        [InlineData("/api/v1/excecoes", "get")]
        [InlineData("/api/v1/excecoes", "post")]
        [InlineData("/api/v1/excecoes/contagens", "get")]
        [InlineData("/api/v1/excecoes/{id}", "get")]
        [InlineData("/api/v1/excecoes/{id}/aprovar", "post")]
        [InlineData("/api/v1/excecoes/{id}/reprovar", "post")]
        [InlineData("/api/v1/excecoes/{id}/revogar", "post")]
        [InlineData("/api/v1/excecoes/{id}/excluir", "post")]
        [InlineData("/api/v1/excecoes/{id}/cancelar", "post")]
        [InlineData("/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/etapas/{etapa}/excecoes-em-lote", "post")]
        public async Task Rotas(string rota, string metodo)
        {
            var doc = await LerAsync();

            doc["paths"]![rota]![metodo].Should().NotBeNull();
        }
    }
}
