using System.ComponentModel;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Integration.Tests.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Aplicacoes
{
    // A1b critério 6 na borda HTTP (PostgreSQL/Redis reais via fixture; precisa do Docker).
    [Trait("Fatia", "A1b")]
    public sealed class LimiteDeCorpoHttpA1bTests(ApiDeTeste api) : IClassFixture<ApiDeTeste>
    {
        private const int Limite = 64 * 1024;

        // Aplicação, Projeto, Ambiente, Destino, dependência, papel e política.
        public static TheoryData<string, string> Rotas()
        {
            var id = Guid.NewGuid();
            return new TheoryData<string, string>
            {
                { "POST", "/api/v1/aplicacoes" },
                { "PUT", $"/api/v1/aplicacoes/{id}" },
                { "PUT", $"/api/v1/aplicacoes/{id}/workspace" },
                { "PUT", $"/api/v1/aplicacoes/{id}/teto-custo" },
                { "POST", $"/api/v1/aplicacoes/{id}/projetos" },
                { "POST", $"/api/v1/aplicacoes/{id}/papeis" },
                { "PUT", $"/api/v1/aplicacoes/{id}/politicas/dev" },
                { "PUT", $"/api/v1/projetos/{id}" },
                { "PUT", $"/api/v1/projetos/{id}/dependencias" },
                { "PUT", $"/api/v1/projetos/{id}/ambientes/dev" },
                { "POST", $"/api/v1/projetos/{id}/ambientes/dev/destinos" },
                { "PUT", $"/api/v1/projetos/{id}/ambientes/dev/destinos/{id}" },
            };
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private async Task<HttpResponseMessage> EnviarAsync(string metodo, string url, string corpo)
        {
            var app = api.WithWebHostBuilder(b => b.UseSetting("Features:A1", "true"));
            var tokens = ProvedorOidcFalso.Tokens("n", "mor", ["mor"]);
            var id = Guid.NewGuid().ToString("N");
            await app.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, "mor", tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            var cliente = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(new HttpMethod(metodo), url)
            {
                Content = new StringContent(corpo, Encoding.UTF8, "application/json")
            };
            pedido.Headers.Add("Cookie", $"esteira_session={id}");
            return await cliente.SendAsync(pedido, Ct);
        }

        [Theory, DisplayName("[A1b] Corpo acima de 64 KB responde 413; abaixo, a rota segue (não é 413)")]
        [MemberData(nameof(Rotas), MemberType = typeof(LimiteDeCorpoHttpA1bTests))]
        public async Task Corpo(string metodo, string url)
        {
            var grande = "{\"nome\":\"" + new string('a', Limite + 1) + "\"}";
            (await EnviarAsync(metodo, url, grande)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);

            (await EnviarAsync(metodo, url, "{}")).StatusCode.Should().NotBe(HttpStatusCode.RequestEntityTooLarge);
        }
    }
}
