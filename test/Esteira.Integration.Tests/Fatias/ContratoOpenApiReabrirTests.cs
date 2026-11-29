using System.ComponentModel;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Http;

namespace Esteira.Integration.Tests.Fatias
{
    // P2c.2: o front gera os tipos do OpenAPI; a rota de reabrir precisa estar descrita como as de aprovar e reprovar.
    [Trait("Fatia", "P2c")]
    public class ContratoOpenApiReabrirTests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private const string Rota = "/api/v1/aplicacoes/{id}/fatias/{codigo}/reabrir";

        [Theory, DisplayName("Descreve o Reabrir com 202 (AcoesPedidasDto) e os erros de negócio como RespostaDeErro")]
        [InlineData("403")]
        [InlineData("404")]
        [InlineData("409")]
        public async Task Rota_descrita(string erro)
        {
            var doc = JsonNode.Parse(await api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;

            var respostas = doc["paths"]![Rota]!["post"]!["responses"]!.AsObject();

            respostas["202"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/AcoesPedidasDto");
            respostas[erro]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/RespostaDeErro");
            doc["paths"]![Rota]!["post"]!["requestBody"].Should().BeNull("o Reabrir não recebe texto");
        }
    }
}
