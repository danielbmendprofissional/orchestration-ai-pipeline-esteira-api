using System.ComponentModel;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Http;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Esteira.Integration.Tests.Aguardando
{
    // E3b.3: o front gera os tipos do OpenAPI; a lista e a contagem da caixa precisam estar descritas.
    [Trait("Fatia", "E3b")]
    public class ContratoOpenApiAguardandoE3bTests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private readonly WebApplicationFactory<Program> _api = api.WithWebHostBuilder(b =>
        {
            foreach (var f in new[] { "E3b", "E3", "E3c", "P1" })
                b.UseSetting($"Features:{f}", "true");
        });

        private async Task<JsonNode> DocAsync()
            => JsonNode.Parse(await _api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;

        private static IEnumerable<string> Props(JsonNode doc, string schema) => doc["components"]!["schemas"]![schema]!["properties"]!.AsObject().Select(p => p.Key);

        [Fact, DisplayName("GET /aguardando: lista de ItemDaCaixaDto, com o filtro aplicacao e os erros como RespostaDeErro")]
        public async Task Lista()
        {
            var doc = await DocAsync();
            var get = doc["paths"]!["/api/v1/aguardando"]!["get"]!;

            get["responses"]!["200"]!["content"]!["application/json"]!["schema"]!["items"]!["$ref"]!.GetValue<string>()
                .Should().Be("#/components/schemas/ItemDaCaixaDto");
            get["parameters"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).Should().Contain("aplicacao");
            Props(doc, "ItemDaCaixaDto").Should().Contain(["id", "secao", "tipo", "titulo", "referencia", "contexto", "evidencias", "aplicacao", "papel", "haMinutos", "link", "acoes"]);
        }

        [Fact, DisplayName("GET /aguardando/contagem: ContagemDaCaixaDto { total, decisoes } e 401 como RespostaDeErro")]
        public async Task Contagem()
        {
            var doc = await DocAsync();
            var respostas = doc["paths"]!["/api/v1/aguardando/contagem"]!["get"]!["responses"]!;

            respostas["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/ContagemDaCaixaDto");
            respostas["401"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/RespostaDeErro");
            Props(doc, "ContagemDaCaixaDto").Should().BeEquivalentTo(["total", "decisoes"]);
        }
    }
}
