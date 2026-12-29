using System.ComponentModel;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Http;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.5: o front gera os tipos do OpenAPI; as rotas de Cancelar e Rollback e os campos novos da leitura da Entrega precisam estar descritos.
    [Trait("Fatia", "E6")]
    public class ContratoOpenApiCancelamentoERollbackE6Tests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private readonly WebApplicationFactory<Program> _api = api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E6", "true");
        });

        private async Task<JsonNode> DocAsync()
            => JsonNode.Parse(await _api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;

        private static IEnumerable<string> Props(JsonNode doc, string schema) => doc["components"]!["schemas"]![schema]!["properties"]!.AsObject().Select(p => p.Key);

        private static string Ref(JsonNode resposta) => resposta["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>();

        [Fact, DisplayName("Leitura da Entrega: Fluxo cancelamento e rollback, Fatia comContract e as permissões novas")]
        public async Task Leitura()
        {
            var doc = await DocAsync();

            Props(doc, "FluxoDaEntregaDto").Should().Contain(["cancelamento", "rollback", "alvoDoRollback"]);
            Props(doc, "AlvoDoRollbackDto").Should().BeEquivalentTo(["sha", "versao"]);
            Props(doc, "CancelamentoDoFluxoDto").Should().BeEquivalentTo(["destino", "motivo", "por", "em"]);
            Props(doc, "RollbackDoFluxoDto").Should().BeEquivalentTo(["estado", "shaAlvo", "motivo", "por", "contractIgnorado", "pipelineUrl"]);
            Props(doc, "FatiaDaEntregaDto").Should().Contain("comContract");
            Props(doc, "PermissoesDoFluxoDto").Should().Contain(["podeCancelar", "podeReverter", "podeVoltarEntrega", "motivoDeNaoPoder", "podeDesvincular", "podeCancelarEntrega"]);
        }

        [Theory, DisplayName("Rotas de Cancelar e Rollback: 202 e os erros de negócio como RespostaDeErro")]
        [InlineData("/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/cancelar")]
        [InlineData("/api/v1/entregas/{entregaId}/cancelar")]
        [InlineData("/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/rollback")]
        [InlineData("/api/v1/entregas/{entregaId}/rollback")]
        [InlineData("/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/rollback/reexecutar")]
        public async Task Rotas(string rota)
        {
            var doc = await DocAsync();
            var respostas = doc["paths"]![rota]!["post"]!["responses"]!;

            respostas["202"].Should().NotBeNull();
            foreach (var erro in new[] { "403", "404", "409" })
                Ref(respostas[erro]!).Should().Be("#/components/schemas/RespostaDeErro");
        }
    }
}
