using System.ComponentModel;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Http;

namespace Esteira.Integration.Tests.Entregas
{
    // E5.2: o front gera os tipos do OpenAPI; as rotas de Notas precisam estar descritas como as outras rotas do Fluxo.
    [Trait("Fatia", "E5")]
    public class ContratoOpenApiNotasE5Tests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private const string RotaLeitura = "/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/notas";
        private const string RotaGerar = "/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/notas/gerar";

        private async Task<JsonNode> DocAsync()
            => JsonNode.Parse(await api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;

        [Fact, DisplayName("Leitura das Notas: 200 NotasDoFluxoDto com estado, notas, mudancasTecnicas e permissoes; 404 RespostaDeErro")]
        public async Task Leitura()
        {
            var doc = await DocAsync();
            var respostas = doc["paths"]![RotaLeitura]!["get"]!["responses"]!.AsObject();

            respostas["200"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/NotasDoFluxoDto");
            respostas["404"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/RespostaDeErro");
            var props = doc["components"]!["schemas"]!["NotasDoFluxoDto"]!["properties"]!.AsObject().Select(p => p.Key);
            props.Should().Contain(["estado", "notas", "mudancasTecnicas", "permissoes"]);
            doc["components"]!["schemas"]!["NotaDto"]!["properties"]!.AsObject().Select(p => p.Key)
                .Should().Contain(["codigoFatia", "titulo", "texto", "origem", "editadaPor", "editadaEm", "versao"]);
            doc["components"]!["schemas"]!["PermissoesDasNotasDto"]!["properties"]!.AsObject().Select(p => p.Key).Should().Contain(["podeEditar", "podeGerar"]);
        }

        [Theory, DisplayName("Gerar: 204 sem corpo e os erros de negócio como RespostaDeErro")]
        [InlineData("403")]
        [InlineData("404")]
        [InlineData("409")]
        [InlineData("503")]
        public async Task Gerar(string erro)
        {
            var doc = await DocAsync();
            var post = doc["paths"]![RotaGerar]!["post"]!;

            post["responses"]!["204"].Should().NotBeNull();
            post["responses"]![erro]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/RespostaDeErro");
            post["requestBody"].Should().BeNull("o Gerar não recebe corpo");
        }
    }
}
