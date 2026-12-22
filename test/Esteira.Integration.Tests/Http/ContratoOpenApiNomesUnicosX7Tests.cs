using System.ComponentModel;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Http
{
    // X7 (critério 1): o nome do schema é o nome simples do tipo; dois tipos com o mesmo nome viram um só no documento e o front gera o tipo errado.
    [Trait("Fatia", "X7")]
    public class ContratoOpenApiNomesUnicosX7Tests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        [Theory, DisplayName("Cada schema do documento OpenAPI tem um só tipo por trás")]
        [InlineData("v1")]
        [InlineData("pipeline-v2")]
        public async Task NomesUnicos(string documento)
        {
            // Anota o tipo de cada nome de schema enquanto o documento é gerado: no JSON publicado a colisão já sumiu.
            var tiposPorSchema = new Dictionary<string, HashSet<Type>>();
            WebApplicationFactory<Program> host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
                s.PostConfigure<OpenApiOptions>(documento, o =>
                {
                    var original = o.CreateSchemaReferenceId;
                    o.CreateSchemaReferenceId = info =>
                    {
                        var nome = original(info);
                        if (nome is not null)
                        {
                            lock (tiposPorSchema)
                            {
                                if (!tiposPorSchema.TryGetValue(nome, out var tipos))
                                    tiposPorSchema[nome] = tipos = [];
                                tipos.Add(Nullable.GetUnderlyingType(info.Type) ?? info.Type);
                            }
                        }
                        return nome;
                    };
                })));

            await host.CreateClient().GetStringAsync($"/openapi/{documento}.json", TestContext.Current.CancellationToken);

            tiposPorSchema.Should().NotBeEmpty();
            tiposPorSchema.Where(p => p.Value.Count > 1)
                .Select(p => $"{p.Key}: {string.Join(", ", p.Value.Select(t => t.FullName).Order())}")
                .Should().BeEmpty();
        }
    }
}
