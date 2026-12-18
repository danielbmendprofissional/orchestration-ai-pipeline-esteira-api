using Esteira.Integration.Tests.Entregas;
using System.ComponentModel;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Domain.Common.Resultados;
using Esteira.Integration.Tests.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Esteira.Integration.Tests.Aplicacoes
{
    // A1b.4, critérios 8 a 11 na borda HTTP: consulta do grupo atrás de Features:A1b e podeVer em /permissoes.
    [Trait("Fatia", "A1b")]
    public sealed class ConsultarGrupoHttpA1bTests : IClassFixture<ApiDeTeste>
    {
        private const string Rota = "/api/v1/aplicacoes/gitlab/grupo?caminho=valuto%2Fsub";

        private readonly ApiDeTeste _api;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();

        public ConsultarGrupoHttpA1bTests(ApiDeTeste api)
        {
            _api = api;
            _gitlab.ObterGrupoAsync("valuto/sub", Arg.Any<CancellationToken>())
                .Returns(Result<GrupoGitLabDto>.Sucesso(new GrupoGitLabDto(987_654_321, "valuto/sub", "Valuto Sub")));
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private WebApplicationFactory<Program> Com(string a1b) => _api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:A1", "true");
            b.UseSetting("Features:A1b", a1b);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IGitLab>();
                s.AddSingleton(_gitlab);
            });
        });

        private static async Task<HttpResponseMessage> GetAsync(WebApplicationFactory<Program> app, string url, string sub, params string[] perfis)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", sub, perfis);
            var id = Guid.NewGuid().ToString("N");
            await app.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            var cliente = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Get, url);
            pedido.Headers.Add("Cookie", $"esteira_session={id}");
            return await cliente.SendAsync(pedido, Ct);
        }

        [Theory, DisplayName("10: flag A1b desligado ou ausente responde 404 na consulta do grupo")]
        [InlineData("false")]
        [InlineData("")]
        public async Task FlagDesligado_404(string valor)
        {
            var resposta = await GetAsync(Com(valor), Rota, "mor-a1b", "mor");

            resposta.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await _gitlab.DidNotReceiveWithAnyArgs().ObterGrupoAsync(default!, default);
        }

        [Fact, DisplayName("9: quem não é MOR recebe 403 acesso.papel-insuficiente")]
        public async Task NaoMor_403()
        {
            var resposta = await GetAsync(Com("true"), Rota, "dev-a1b");

            resposta.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await resposta.Content.ReadAsStringAsync(Ct)).Should().Contain("acesso.papel-insuficiente");
        }

        [Fact, DisplayName("8: MOR recebe 200 com caminho, nome e jaVinculado")]
        public async Task Mor_200()
        {
            var resposta = await GetAsync(Com("true"), Rota, "mor-a1b", "mor");

            resposta.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync(Ct));
            doc.RootElement.GetProperty("caminho").GetString().Should().Be("valuto/sub");
            doc.RootElement.GetProperty("nome").GetString().Should().Be("Valuto Sub");
            doc.RootElement.GetProperty("jaVinculado").GetBoolean().Should().BeFalse();
        }

        [Fact, DisplayName("11: /permissoes devolve podeVer (MOR verdadeiro, sem papel falso), mesmo com A1b desligado")]
        public async Task PodeVer_NaoDependeDoFlag()
        {
            var app = Com("false");

            using var mor = JsonDocument.Parse(await (await GetAsync(app, "/api/v1/aplicacoes/permissoes", "mor-pv", "mor")).Content.ReadAsStringAsync(Ct));
            using var sem = JsonDocument.Parse(await (await GetAsync(app, "/api/v1/aplicacoes/permissoes", "sem-papel-pv")).Content.ReadAsStringAsync(Ct));

            mor.RootElement.GetProperty("podeVer").GetBoolean().Should().BeTrue();
            sem.RootElement.GetProperty("podeVer").GetBoolean().Should().BeFalse();
        }

        [Fact, DisplayName("OpenAPI descreve a rota da consulta do grupo e o podeVer")]
        public async Task OpenApi()
        {
            var doc = JsonNode.Parse(await _api.CreateClient().GetStringAsync("/openapi/v1.json", Ct))!;

            var respostas = doc["paths"]!["/api/v1/aplicacoes/gitlab/grupo"]!["get"]!["responses"]!.AsObject();
            respostas.ContainsKey("200").Should().BeTrue();
            respostas.ContainsKey("403").Should().BeTrue();
            doc["components"]!["schemas"]!["GrupoGitLabConsultadoDto"]!["properties"]!.AsObject().Select(p => p.Key)
                .Should().BeEquivalentTo("caminho", "nome", "jaVinculado");
            doc["components"]!["schemas"]!["PermissoesGlobaisAplicacao"]!["properties"]!.AsObject().ContainsKey("podeVer").Should().BeTrue();
        }
    }
}
