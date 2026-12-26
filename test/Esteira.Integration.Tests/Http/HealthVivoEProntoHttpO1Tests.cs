using System.Net;
using AwesomeAssertions;
using Esteira.Integration.Tests.Infraestrutura;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Esteira.Integration.Tests.Http
{
    // Critérios 1 a 3 da O1: /health/live sem dependência, /health/ready com as quatro e os dois só nas redes permitidas.
    [Trait("Fatia", "O1")]
    public sealed class HealthVivoEProntoHttpO1Tests(InfraestruturaFixture infra)
    {
        // Endereço em que ninguém escuta.
        private const string Porta = "1";

        private static async Task<WebApplication> KeycloakFalsoAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var app = builder.Build();
            app.MapGet("/realms/esteira/.well-known/openid-configuration", () => Results.Ok());
            await app.StartAsync(TestContext.Current.CancellationToken);
            return app;
        }

        private WebApplicationFactory<Program> Api(string keycloak, string? fora = null)
            => new ApiEmAmbiente(infra, "Staging", portaHttps: null).WithWebHostBuilder(b =>
            {
                b.UseSetting("Keycloak:Authority", $"{keycloak}/realms/esteira");

                switch (fora)
                {
                    case "postgres":
                        b.UseSetting("ConnectionStrings:Postgres", $"Host=127.0.0.1;Port={Porta};Database=x;Username=x;Password=x;Timeout=2");
                        break;
                    case "redis":
                        b.UseSetting("ConnectionStrings:Redis", $"127.0.0.1:{Porta},abortConnect=false,connectTimeout=500,syncTimeout=500,asyncTimeout=500");
                        break;
                    case "rabbitmq":
                        b.UseSetting("RabbitMQ:Host", "127.0.0.1");
                        b.UseSetting("RabbitMQ:Port", Porta);
                        // Sem o broker o host esperaria o bus subir para sempre.
                        b.ConfigureTestServices(s => s.Configure<MassTransitHostOptions>(o => o.WaitUntilStarted = false));
                        break;
                    case "keycloak":
                        b.UseSetting("Keycloak:Authority", $"http://127.0.0.1:{Porta}/realms/esteira");
                        break;
                }
            });

        private static Task<HttpResponseMessage> GetAsync(WebApplicationFactory<Program> api, string url, string? ip = null, string? cookie = null)
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Get, url);

            if (ip is not null)
                pedido.Headers.Add("X-Forwarded-For", ip);
            if (cookie is not null)
                pedido.Headers.Add("Cookie", cookie);

            return cliente.SendAsync(pedido, TestContext.Current.CancellationToken);
        }

        [Theory]
        [InlineData("postgres")]
        [InlineData("redis")]
        [InlineData("rabbitmq")]
        [InlineData("keycloak")]
        public async Task Live_responde_200_com_a_dependencia_fora_e_ready_responde_503(string dependencia)
        {
            await using var keycloak = await KeycloakFalsoAsync();
            using var api = Api(keycloak.Urls.Single(), dependencia);

            (await GetAsync(api, "/health/live")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await GetAsync(api, "/health/ready")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await GetAsync(api, "/health")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }

        [Fact]
        public async Task Ready_responde_200_com_as_dependencias_no_ar()
        {
            await using var keycloak = await KeycloakFalsoAsync();
            using var api = Api(keycloak.Urls.Single());

            (await GetAsync(api, "/health/ready")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task Live_com_cookie_de_sessao_nao_consulta_o_Redis()
        {
            await using var keycloak = await KeycloakFalsoAsync();
            using var api = Api(keycloak.Urls.Single(), "redis");

            var resposta = await GetAsync(api, "/health/live", cookie: $"esteira_session={new string('a', 43)}");

            resposta.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Theory]
        [InlineData("/health/live")]
        [InlineData("/health/ready")]
        public async Task Live_e_ready_respondem_404_fora_das_redes_permitidas(string url)
        {
            await using var keycloak = await KeycloakFalsoAsync();
            using var api = Api(keycloak.Urls.Single());

            (await GetAsync(api, url, "203.0.113.9")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await GetAsync(api, url, "10.1.2.3")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }
}
