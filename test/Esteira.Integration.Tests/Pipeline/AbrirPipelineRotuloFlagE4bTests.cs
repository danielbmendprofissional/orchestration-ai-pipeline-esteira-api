using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Esteira.Integration.Tests.Pipeline
{
    // E4b.7 (critério 16): sem Features:E4b (ou sem Features:E4) o esteira-abrir de `rotulo` segue recusado como na E4. A API é a real, com o handler real.
    [Trait("Fatia", "E4b")]
    public sealed class AbrirPipelineRotuloFlagE4bTests(PipelineApiReal api, InfraestruturaFixture infra) : IClassFixture<PipelineApiReal>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private async Task<(HttpStatusCode Status, JsonNode Corpo)> RotuloAsync(WebApplicationFactory<Program> fabrica, CenarioDePipeline c)
        {
            var corpo = new JsonObject
            {
                ["process"] = "rotulo",
                ["env"] = "",
                ["entrega_id"] = c.Entrega.PublicId.ToString(),
                ["fluxo_id"] = c.Fluxo.PublicId.ToString(),
                ["sha"] = CenarioDePipeline.Sha,
                ["projeto"] = c.Caminho,
                ["pipeline_id"] = "1",
                ["versao"] = "1.0.0",
                ["atalho_por"] = "",
                ["atalho_motivo"] = "",
                ["flag_somente_leitura"] = false
            };
            var pedido = new HttpRequestMessage(HttpMethod.Post, "/api/pipeline/v2/abrir")
            {
                Content = new StringContent(corpo.ToJsonString(), Encoding.UTF8, "application/json")
            };
            pedido.Headers.TryAddWithoutValidation("Authorization", "Bearer " + api.Emissor.IdToken(c.Caminho));
            var resposta = await fabrica.CreateClient().SendAsync(pedido, Ct);
            return (resposta.StatusCode, JsonNode.Parse(await resposta.Content.ReadAsStringAsync(Ct))!);
        }

        [Theory, DisplayName("16: esteira-abrir de rotulo com E4b desligada, ou com E4b ligada e E4 desligada, responde 422 pipeline.processo-nao-suportado")]
        [InlineData("true", "")]
        [InlineData("", "true")]
        [InlineData("", "")]
        public async Task Recusado(string e4, string e4b)
        {
            var c = await CenarioDePipeline.CriarAsync(infra);
            var fabrica = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:E4", e4);
                b.UseSetting("Features:E4b", e4b);
            });

            var (status, corpo) = await RotuloAsync(fabrica, c);

            status.Should().Be(HttpStatusCode.UnprocessableEntity);
            corpo["errors"]![0]!["code"]!.GetValue<string>().Should().Be("pipeline.processo-nao-suportado");
        }
    }
}
