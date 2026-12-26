using System.Net;
using AwesomeAssertions;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Esteira.Integration.Tests.Http
{
    // Critérios 6 e 8 da X5: cache do /health e /health + /metrics só das redes permitidas.
    [Trait("Fatia", "X5")]
    public sealed class HealthEMetricasHttpX5Tests(InfraestruturaFixture infra)
    {
        private sealed class VerificacaoContada : IHealthCheck
        {
            private int _execucoes;

            public int Execucoes => _execucoes;

            public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _execucoes);
                return Task.FromResult(HealthCheckResult.Unhealthy());
            }
        }

        private static Task<HttpResponseMessage> GetAsync(WebApplicationFactory<Program> api, string url, string? ip = null)
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var pedido = new HttpRequestMessage(HttpMethod.Get, url);

            if (ip is not null)
                pedido.Headers.Add("X-Forwarded-For", ip);

            return cliente.SendAsync(pedido, TestContext.Current.CancellationToken);
        }

        private WebApplicationFactory<Program> ComContador(VerificacaoContada verificacao, string? cacheEmSegundos = null)
            => new ApiEmAmbiente(infra, "Staging", portaHttps: null).WithWebHostBuilder(b =>
            {
                if (cacheEmSegundos is not null)
                    b.UseSetting("Seguranca:CacheDoHealthSegundos", cacheEmSegundos);

                b.ConfigureTestServices(s => s.AddHealthChecks().AddCheck("contada", verificacao));
            });

        [Fact]
        public async Task Health_chamado_de_novo_dentro_de_10s_devolve_o_mesmo_resultado_sem_consultar_as_dependencias()
        {
            var verificacao = new VerificacaoContada();
            using var api = ComContador(verificacao);

            var primeira = await GetAsync(api, "/health");
            var segunda = await GetAsync(api, "/health");

            primeira.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            segunda.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            verificacao.Execucoes.Should().Be(1);
        }

        [Fact]
        public async Task A_validade_do_cache_do_health_vem_da_configuracao()
        {
            var verificacao = new VerificacaoContada();
            using var api = ComContador(verificacao, cacheEmSegundos: "0");

            await GetAsync(api, "/health");
            await GetAsync(api, "/health");

            verificacao.Execucoes.Should().Be(2);
        }

        [Theory]
        [InlineData("/health", "203.0.113.9")]
        [InlineData("/HEALTH/", "203.0.113.9")]
        [InlineData("/metrics", "203.0.113.9")]
        [InlineData("/metrics/", "2001:db8::1")]
        [InlineData("/health", "172.32.0.1")]
        public async Task Health_e_metrics_respondem_404_fora_das_redes_permitidas(string url, string ip)
        {
            var verificacao = new VerificacaoContada();
            using var api = ComContador(verificacao);

            (await GetAsync(api, url, ip)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            verificacao.Execucoes.Should().Be(0);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("127.0.0.1")]
        [InlineData("::1")]
        [InlineData("10.1.2.3")]
        [InlineData("::ffff:10.1.2.3")]
        [InlineData("172.31.255.254")]
        [InlineData("192.168.0.10")]
        [InlineData("fd00::1")]
        public async Task Loopback_redes_privadas_e_requisicao_sem_IP_acessam_health_e_metrics(string? ip)
        {
            using var api = new ApiEmAmbiente(infra, "Staging", portaHttps: null);

            // 503 ou 200 conforme as dependências; o que importa é não ser escondido.
            (await GetAsync(api, "/health", ip)).StatusCode.Should().NotBe(HttpStatusCode.NotFound);
            (await GetAsync(api, "/metrics", ip)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        [Fact]
        public async Task As_redes_configuradas_substituem_o_padrao_e_nao_afetam_outras_rotas()
        {
            using var api = new ApiEmAmbiente(infra, "Staging", portaHttps: null)
                .WithWebHostBuilder(b => b.UseSetting("Seguranca:RedesPermitidas:0", "203.0.113.0/24"));

            (await GetAsync(api, "/metrics", "203.0.113.9")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await GetAsync(api, "/metrics", "10.1.2.3")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await GetAsync(api, "/api/v1/usuarios/me", "10.1.2.3")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }
}
