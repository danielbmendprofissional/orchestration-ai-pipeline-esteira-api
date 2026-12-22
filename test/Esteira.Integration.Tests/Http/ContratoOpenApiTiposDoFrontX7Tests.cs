using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AwesomeAssertions;
using Esteira.Application.Fatias;

namespace Esteira.Integration.Tests.Http
{
    // X7: o front gera os tipos do `v1` com openapi-typescript (--default-non-nullable); o documento tem de dizer o que o JSON faz.
    [Trait("Fatia", "X7")]
    public class ContratoOpenApiTiposDoFrontX7Tests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private async Task<JsonNode> LerAsync()
            => JsonNode.Parse(await api.CreateClient().GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken))!;

        private static JsonObject Schemas(JsonNode doc) => doc["components"]!["schemas"]!.AsObject();

        private static IEnumerable<string> Obrigatorias(JsonNode schema) => schema["required"]?.AsArray().Select(r => r!.GetValue<string>()) ?? [];

        private static IEnumerable<string> Tipos(JsonNode? schema) => schema?["type"] switch
        {
            JsonArray a => a.Select(t => t!.GetValue<string>()),
            JsonValue v => [v.GetValue<string>()],
            _ => []
        };

        private static bool AceitaNulo(JsonNode propriedade)
            => Tipos(propriedade).Contains("null") || (propriedade["oneOf"]?.AsArray().Any(o => Tipos(o).Contains("null")) ?? false);

        private static IEnumerable<(string Caminho, JsonObject No)> Nos(JsonNode? no, string caminho)
        {
            if (no is JsonObject o)
            {
                yield return (caminho, o);
                foreach (var (chave, filho) in o)
                    foreach (var n in Nos(filho, $"{caminho}/{chave}"))
                        yield return n;
            }
            else if (no is JsonArray a)
                for (var i = 0; i < a.Count; i++)
                    foreach (var n in Nos(a[i], $"{caminho}/{i}"))
                        yield return n;
        }

        [Fact, DisplayName("Propriedade de schema não publica default (o gerador a tornaria obrigatória)")]
        public async Task SemDefault()
        {
            var doc = await LerAsync();

            Schemas(doc).SelectMany(s => (s.Value!["properties"]?.AsObject() ?? []).Where(p => p.Value!.AsObject().ContainsKey("default")).Select(p => $"{s.Key}.{p.Key}"))
                .Should().BeEmpty();
        }

        [Fact, DisplayName("Campo omitido quando nulo (JsonIgnore) não é required nem anulável")]
        public async Task OmitidosQuandoNulos()
        {
            var schemas = Schemas(await LerAsync());
            var omitidos = typeof(FatiaDoPainelDto).Assembly.GetExportedTypes()
                .Where(t => schemas.ContainsKey(t.Name))
                .SelectMany(t => t.GetProperties()
                    .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition == JsonIgnoreCondition.WhenWritingNull)
                    .Select(p => (Schema: t.Name, Campo: JsonNamingPolicy.CamelCase.ConvertName(p.Name))))
                .ToList();

            omitidos.Should().Contain(("AmbienteDoPainelDto", "versao")).And.Contain(("IndicadoresDoPainelDto", "aguardandoVoce"));
            omitidos.Where(o => Obrigatorias(schemas[o.Schema]!).Contains(o.Campo)).Should().BeEmpty();
            omitidos.Where(o => AceitaNulo(schemas[o.Schema]!["properties"]![o.Campo]!)).Should().BeEmpty();
        }

        [Fact, DisplayName("Campo anulável de corpo de request não é required (a API aceita o corpo sem ele)")]
        public async Task CorpoDeRequest()
        {
            var schemas = Schemas(await LerAsync());
            var requests = schemas.Where(s => s.Key.EndsWith("Request", StringComparison.Ordinal)).ToList();

            requests.Select(r => r.Key).Should().Contain("LiberarDepoisRequest");
            requests.SelectMany(s => Obrigatorias(s.Value!).Where(c => AceitaNulo(s.Value!["properties"]![c]!)).Select(c => $"{s.Key}.{c}"))
                .Should().BeEmpty();
        }

        [Fact, DisplayName("Número sai só como número, nunca número ou texto")]
        public async Task Numeros()
        {
            var doc = await LerAsync();

            Nos(doc, "#").Where(n => Tipos(n.No).Contains("string") && Tipos(n.No).Intersect(["integer", "number"]).Any())
                .Select(n => n.Caminho).Should().BeEmpty();
        }

        [Fact, DisplayName("Liberação do Painel: autor e motivo somem do JSON quando nulos, então não são required")]
        public async Task LiberacaoDoPainel()
        {
            var schema = Schemas(await LerAsync())["LiberacaoDoPainelDto"]!;

            Obrigatorias(schema).Should().NotContain(["decididaPor"]).And.NotContain(["excluidaPor"]).And.NotContain(["motivoExclusao"]);
            Obrigatorias(schema).Should().Contain(["estado", "idadeDias", "liberadaDepois", "entregaId"]);
        }

        [Fact, DisplayName("chaveDoTipo do Achado sai sempre, então é required")]
        public async Task ChaveDoTipoDoAchado()
            => Obrigatorias(Schemas(await LerAsync())["AchadoDto"]!).Should().Contain("chaveDoTipo");

        [Fact, DisplayName("Propriedade sempre serializada continua required")]
        public async Task SempreSerializadas()
        {
            var schemas = Schemas(await LerAsync());

            Obrigatorias(schemas["AmbienteDoPainelDto"]!).Should().Contain("estado");
            Obrigatorias(schemas["IndicadoresDoPainelDto"]!).Should().Contain(["abertas", "bloqueadasOuComFalha", "tempoMedioAteProducao"]);
            Obrigatorias(schemas["ExclusaoDaFatiaDto"]!).Should().Contain(["excluidaPor", "motivo", "idadeDias", "semFlag"]);
            // ContratoComNulosResolver: saem mesmo nulos.
            Obrigatorias(schemas["EntregaNaListaDto"]!).Should().Contain(["id", "nome", "vezDe"]);
            Obrigatorias(schemas["FluxoDaAberturaRequest"]!).Should().Contain("projetoId");
        }
    }
}
