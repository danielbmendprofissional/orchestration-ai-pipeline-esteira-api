using System.ComponentModel;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Integration.Tests.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.6 (critério 24): o front gera os tipos do OpenAPI; as rotas da Liberação e os campos novos da leitura da Entrega precisam estar descritos.
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // E7.6: o leitor de divergência e as Ações ler-flags são globais (banco e filas divididos); estes testes não rodam em paralelo entre si
    public class ContratoOpenApiLiberacaoE7Tests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        // Os hosts de ApiDeTeste dividem as filas: este também pode consumir a Ação de outro teste, então o IGitLab falso responde igual ao dos demais.
        private readonly WebApplicationFactory<Program> _api = api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E7", "true");
            b.ConfigureTestServices(s =>
            {
                SemLeitorPeriodicoDeFlags.Remover(s);
                s.RemoveAll<IGitLab>();
                s.AddSingleton(GitLabDaLiberacaoFalso.Configurar(Substitute.For<IGitLab>()));
            });
        });

        private const string RotaLiberar = "/api/v1/entregas/{entregaId}/liberacao";
        private const string RotaReexecutar = "/api/v1/entregas/{entregaId}/fatias/{codigoFatia}/liberacao/reexecutar";
        private const string RotaDesligar = "/api/v1/aplicacoes/{aplicacaoId}/fatias/{codigoFatia}/flag/desligar";
        private const string RotaReaplicar = "/api/v1/aplicacoes/{aplicacaoId}/fatias/{codigoFatia}/flag/reaplicar";

        private async Task<JsonNode> DocAsync()
            => JsonNode.Parse(await _api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;

        private static IEnumerable<string> Props(JsonNode doc, string schema) => doc["components"]!["schemas"]![schema]!["properties"]!.AsObject().Select(p => p.Key);

        private static string Ref(JsonNode resposta) => resposta["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>();

        [Fact, DisplayName("Leitura da Entrega: Fatia liberacao, Fluxo flagsDeProducao e permissoes novas")]
        public async Task Leitura()
        {
            var doc = await DocAsync();

            Props(doc, "FatiaDaEntregaDto").Should().Contain("liberacao");
            Props(doc, "LiberacaoDaFatiaDto").Should().BeEquivalentTo(["estado", "semFlag", "decididaPor", "autoaprovacao", "excluidaPor", "excluidaEm", "motivoDaExclusao"]);
            Props(doc, "FluxoDaEntregaDto").Should().Contain("flagsDeProducao");
            Props(doc, "FlagDeProducaoDto").Should().BeEquivalentTo(["fatia", "ligado", "estado", "divergente", "pipelineUrl", "resultadoNaoRegistrado"]);
            Props(doc, "PermissoesDoFluxoDto").Should().Contain(["podeLiberar", "podeDesligar", "podeReaplicar"]);
        }

        [Theory, DisplayName("Rotas da Liberação: 202 com o DTO e os erros de negócio como RespostaDeErro")]
        [InlineData(RotaLiberar, "LiberacaoDecididaDto", "403", "404", "409", "422")]
        [InlineData(RotaReexecutar, "LiberacaoDecididaDto", "403", "404", "409", null)]
        [InlineData(RotaDesligar, "FlagAlteradoDto", "403", "404", "409", "400")]
        [InlineData(RotaReaplicar, "FlagAlteradoDto", "403", "404", "409", null)]
        public async Task Rotas(string rota, string dto, string e1, string e2, string e3, string? e4)
        {
            var doc = await DocAsync();
            var respostas = doc["paths"]![rota]!["post"]!["responses"]!;

            Ref(respostas["202"]!).Should().Be($"#/components/schemas/{dto}");
            foreach (var erro in new[] { e1, e2, e3, e4 }.OfType<string>())
                Ref(respostas[erro]!).Should().Be("#/components/schemas/RespostaDeErro");
        }
    }
}
