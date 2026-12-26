using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Api.Autenticacao;
using Esteira.Domain.Common.Resultados;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Sessao
{
    // Critérios 1–5 da X5: limite em /api/v1/auth/*, IP do cliente, cookies com prefixo, HSTS e id_token.
    [Trait("Fatia", "X5")]
    public sealed class EndurecimentoDaSessaoHttpX5Tests(ApiDeTeste api, InfraestruturaFixture infra) : IClassFixture<ApiDeTeste>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static HttpClient Cliente(WebApplicationFactory<Program> fabrica, string baseAddress = "http://localhost")
            => fabrica.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = false,
                BaseAddress = new Uri(baseAddress)
            });

        private static Task<HttpResponseMessage> EnviarAsync(HttpClient cliente, HttpMethod metodo, string url, string? cookie = null, string? ip = null, string? proto = null)
        {
            var pedido = new HttpRequestMessage(metodo, url);

            if (cookie is not null)
                pedido.Headers.Add("Cookie", cookie);
            if (ip is not null)
                pedido.Headers.Add("X-Forwarded-For", ip);
            if (proto is not null)
                pedido.Headers.Add("X-Forwarded-Proto", proto);

            return cliente.SendAsync(pedido, Ct);
        }

        // Refresh sem cookie: 401 sem tocar em Redis nem em Keycloak; serve para gastar o limite.
        private static Task<HttpResponseMessage> RefreshAsync(HttpClient cliente, string? ip = null)
            => EnviarAsync(cliente, HttpMethod.Post, "/api/v1/auth/refresh", ip: ip);

        [Fact]
        public async Task A_31a_requisicao_do_minuto_em_auth_responde_429_com_Retry_After()
        {
            // ApiEmAmbiente não configura o limite: vale o padrão (30).
            using var fabrica = new ApiEmAmbiente(infra, "Staging", portaHttps: null);
            var cliente = Cliente(fabrica);

            for (var i = 0; i < 30; i++)
                (await RefreshAsync(cliente)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var recusa = await RefreshAsync(cliente);

            recusa.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            recusa.Headers.RetryAfter!.Delta!.Value.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
            var erro = (await recusa.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors")[0];
            erro.GetProperty("code").GetString().Should().Be("auth.limite-excedido");
            erro.GetProperty("type").GetString().Should().Be("TooManyRequests");

            // O limite vale para o conjunto das rotas de auth, não por rota.
            (await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/auth/callback")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        [Fact]
        public async Task O_limite_e_por_IP_do_X_Forwarded_For_e_nao_atinge_outras_rotas()
        {
            using var fabrica = new ApiEmAmbiente(infra, "Staging", portaHttps: null)
                .WithWebHostBuilder(b => b.UseSetting("Seguranca:LimiteDeAuthPorMinuto", "2"));
            var cliente = Cliente(fabrica);

            (await RefreshAsync(cliente, "203.0.113.1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await RefreshAsync(cliente, "203.0.113.1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await RefreshAsync(cliente, "203.0.113.1")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            (await RefreshAsync(cliente, "203.0.113.2")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            // O que o cliente escreve antes do que o proxy acrescenta não escolhe a partição.
            (await RefreshAsync(cliente, "198.51.100.7, 203.0.113.1")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);

            for (var i = 0; i < 4; i++)
                (await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/usuarios/me", ip: "203.0.113.1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact]
        public async Task Em_Development_o_X_Forwarded_For_nao_muda_a_particao_do_limite()
        {
            using var fabrica = api.WithWebHostBuilder(b => b.UseSetting("Seguranca:LimiteDeAuthPorMinuto", "1"));
            var cliente = Cliente(fabrica);

            (await RefreshAsync(cliente, "203.0.113.1")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await RefreshAsync(cliente, "203.0.113.2")).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        [Fact]
        public async Task Com_HTTPS_exigido_login_leitura_e_logout_usam_os_cookies_com_prefixo()
        {
            using var fabrica = api.WithWebHostBuilder(b => b.UseSetting("Autenticacao:RequerHttps", "true"));
            var cliente = Cliente(fabrica);
            var provedor = fabrica.Services.GetRequiredService<ProvedorOidcFalso>();

            var login = await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/auth/login");
            var parametros = QueryHelpers.ParseQuery(login.Headers.Location!.Query);
            var cookieDeLogin = login.Headers.GetValues("Set-Cookie").Single();
            cookieDeLogin.Should().StartWith("__Secure-esteira_login=");
            cookieDeLogin.ToLowerInvariant().Should().Contain("secure").And.Contain("path=/api/v1/auth").And.NotContain("domain=");

            provedor.ResponderTroca = _ => Result<TokensOidc>.Sucesso(ProvedorOidcFalso.Tokens(parametros["nonce"].ToString()));
            var callback = await EnviarAsync(cliente, HttpMethod.Get,
                $"/api/v1/auth/callback?code=c&state={parametros["state"]}", cookieDeLogin.Split(';')[0]);

            var cookies = callback.Headers.GetValues("Set-Cookie").ToArray();
            cookies.Should().ContainSingle(c => c.StartsWith("__Secure-esteira_login=;"));
            var cookieDeSessao = cookies.Single(c => c.StartsWith("__Host-esteira_session="));
            cookieDeSessao.ToLowerInvariant().Should().Contain("secure").And.Contain("path=/;").And.NotContain("domain=");
            var par = cookieDeSessao.Split(';')[0];

            (await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/usuarios/me", par)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/usuarios/me", par["__Host-".Length..])).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var logout = await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/auth/logout", par);
            var apagado = logout.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-esteira_session=;"));
            apagado.ToLowerInvariant().Should().Contain("secure").And.Contain("expires=thu, 01 jan 1970");
            (await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/usuarios/me", par)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact]
        public async Task Fora_de_Development_a_resposta_HTTPS_leva_Strict_Transport_Security()
        {
            using var fabrica = new ApiEmAmbiente(infra, "Staging", portaHttps: null);

            var direta = await EnviarAsync(Cliente(fabrica, "https://esteira.exemplo"), HttpMethod.Get, "/api/v1/usuarios/me");
            var atrasDoProxy = await EnviarAsync(Cliente(fabrica, "http://esteira.exemplo"), HttpMethod.Get, "/api/v1/usuarios/me", proto: "https");

            direta.Headers.TryGetValues("Strict-Transport-Security", out var diretos).Should().BeTrue();
            diretos!.Single().Should().StartWith("max-age=");
            atrasDoProxy.Headers.Contains("Strict-Transport-Security").Should().BeTrue();
        }

        [Fact]
        public async Task Em_Development_nao_ha_Strict_Transport_Security()
        {
            var resposta = await EnviarAsync(Cliente(api, "https://esteira.exemplo"), HttpMethod.Get, "/api/v1/usuarios/me");

            resposta.Headers.Contains("Strict-Transport-Security").Should().BeFalse();
        }

        public enum IdTokenErrado { OutroEmissor, SemEmissor, OutroPublico, PublicoEmListaSemOCliente, SemPublico }

        private async Task<HttpResponseMessage> CallbackComIdTokenAsync(Func<string, string> idToken)
        {
            var cliente = Cliente(api);
            var provedor = api.Services.GetRequiredService<ProvedorOidcFalso>();

            var login = await EnviarAsync(cliente, HttpMethod.Get, "/api/v1/auth/login");
            var parametros = QueryHelpers.ParseQuery(login.Headers.Location!.Query);
            var nonce = parametros["nonce"].ToString();
            var code = Guid.NewGuid().ToString("N");
            provedor.ResponderTroca = _ => Result<TokensOidc>.Sucesso(ProvedorOidcFalso.Tokens(nonce) with { IdToken = idToken(nonce) });

            return await EnviarAsync(cliente, HttpMethod.Get, $"/api/v1/auth/callback?code={code}&state={parametros["state"]}",
                login.Headers.GetValues("Set-Cookie").Single().Split(';')[0]);
        }

        [Theory]
        [InlineData(IdTokenErrado.OutroEmissor)]
        [InlineData(IdTokenErrado.SemEmissor)]
        [InlineData(IdTokenErrado.OutroPublico)]
        [InlineData(IdTokenErrado.PublicoEmListaSemOCliente)]
        [InlineData(IdTokenErrado.SemPublico)]
        public async Task IdToken_de_outro_emissor_ou_outro_publico_recusa_o_login_sem_criar_sessao(IdTokenErrado caso)
        {
            var resposta = await CallbackComIdTokenAsync(nonce => caso switch
            {
                IdTokenErrado.OutroEmissor => ProvedorOidcFalso.IdToken("user-1", nonce, iss: "https://keycloak.fake/realms/outro"),
                IdTokenErrado.SemEmissor => ProvedorOidcFalso.Jwt(new { sub = "user-1", nonce, aud = "esteira-api" }),
                IdTokenErrado.OutroPublico => ProvedorOidcFalso.IdToken("user-1", nonce, aud: "outro-client"),
                IdTokenErrado.PublicoEmListaSemOCliente => ProvedorOidcFalso.IdToken("user-1", nonce, aud: new[] { "a", "b" }),
                _ => ProvedorOidcFalso.Jwt(new { sub = "user-1", nonce, iss = ProvedorOidcFalso.Emissor })
            });

            resposta.StatusCode.Should().Be(HttpStatusCode.Redirect);
            resposta.Headers.Location!.OriginalString.Should().Be("/");
            resposta.Headers.GetValues("Set-Cookie").Should().NotContain(c => c.StartsWith("esteira_session="));
        }

        [Fact]
        public async Task IdToken_com_o_ClientId_numa_lista_de_publicos_e_aceito()
        {
            var resposta = await CallbackComIdTokenAsync(nonce => ProvedorOidcFalso.IdToken("user-1", nonce, aud: new[] { "account", "esteira-api" }));

            resposta.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith("esteira_session="));
        }
    }
}
