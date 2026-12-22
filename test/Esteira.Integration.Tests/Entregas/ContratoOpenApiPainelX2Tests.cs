using System.ComponentModel;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Http;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Esteira.Integration.Tests.Entregas
{
    // X2: o front gera os tipos do OpenAPI; o painel declara o 400 (aplicacaoId que não é GUID) como a lista.
    [Trait("Fatia", "X2")]
    public class ContratoOpenApiPainelX2Tests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private readonly WebApplicationFactory<Program> _api = api.WithWebHostBuilder(b =>
        {
            foreach (var f in new[] { "X2", "E1b", "E1c" })
                b.UseSetting($"Features:{f}", "true");
        });

        [Fact, DisplayName("GET /entregas/painel declara 200, 400 e 401, os erros como RespostaDeErro")]
        public async Task Respostas()
        {
            var doc = JsonNode.Parse(await _api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;
            var respostas = doc["paths"]!["/api/v1/entregas/painel"]!["get"]!["responses"]!;

            respostas["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/PainelDeEntregasDto");
            foreach (var status in new[] { "400", "401" })
                respostas[status]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/RespostaDeErro");
        }
    }
}
