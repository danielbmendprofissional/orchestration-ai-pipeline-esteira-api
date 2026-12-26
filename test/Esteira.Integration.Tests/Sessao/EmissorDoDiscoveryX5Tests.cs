using System.Net;
using System.Text;
using AwesomeAssertions;
using Esteira.Api.Autenticacao;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Esteira.Integration.Tests.Sessao
{
    // Critério 5 da X5 no adaptador de verdade: o emissor conferido no callback é o `issuer` do discovery, não a Authority.
    [Trait("Fatia", "X5")]
    public sealed class EmissorDoDiscoveryX5Tests
    {
        private sealed class Discovery : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"issuer":"https://publico.fake/realms/esteira","authorization_endpoint":"https://kc.fake/auth","token_endpoint":"https://kc.fake/token"}""",
                        Encoding.UTF8, "application/json")
                });
        }

        [Fact]
        public async Task O_emissor_vem_do_issuer_do_discovery()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Keycloak:Authority"] = "https://kc.fake/realms/esteira"
            }).Build();
            var provedor = new ProvedorOidcKeycloak(new HttpClient(new Discovery()), config, new MemoryCache(new MemoryCacheOptions()), NullLogger<ProvedorOidcKeycloak>.Instance);

            (await provedor.ObterEndpointsAsync()).Emissor.Should().Be("https://publico.fake/realms/esteira");
        }
    }
}
