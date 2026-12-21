using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Esteira.Integration.Tests.Aplicacoes
{
    // E8b.1 na borda HTTP: PUT /aplicacoes/{id}/prazo-limpeza, sob Features:A1 e Features:E8b, com sessão simulada. Precisa do Docker (Testcontainers).
    [Trait("Fatia", "E8b")]
    public sealed class PrazoLimpezaHttpE8bTests : IClassFixture<ApiDeTeste>
    {
        private sealed class RepositorioComBarreira(AplicacaoRepositorio interno, Barreira barreira) : IAplicacaoRepositorio
        {
            public async Task<AplicacaoEntity?> ObterAsync(long id, CancellationToken cancellationToken = default)
            {
                var app = await interno.ObterAsync(id, cancellationToken);
                barreira.Aguardar(cancellationToken);
                return app;
            }

            public Task<bool> SiglaExisteAsync(string sigla, long? exceto, CancellationToken cancellationToken = default) => interno.SiglaExisteAsync(sigla, exceto, cancellationToken);
            public Task<bool> GrupoVinculadoAsync(long grupoGitLabId, CancellationToken cancellationToken = default) => interno.GrupoVinculadoAsync(grupoGitLabId, cancellationToken);
            public Task<decimal?> ObterTetoCustoGravadoAsync(long id, CancellationToken cancellationToken = default) => interno.ObterTetoCustoGravadoAsync(id, cancellationToken);
            public Task<int> ObterPrazoLimpezaGravadoAsync(long id, CancellationToken cancellationToken = default) => interno.ObterPrazoLimpezaGravadoAsync(id, cancellationToken);
            public Task AdicionarAsync(AplicacaoEntity aplicacao, CancellationToken cancellationToken = default) => interno.AdicionarAsync(aplicacao, cancellationToken);
            public Task AdicionarPoliticaAsync(PoliticaSeveridadeEntity politica, CancellationToken cancellationToken = default) => interno.AdicionarPoliticaAsync(politica, cancellationToken);
            public Task<PoliticaSeveridadeEntity?> ObterPoliticaAsync(long aplicacaoId, AmbientePolitica ambiente, CancellationToken cancellationToken = default) => interno.ObterPoliticaAsync(aplicacaoId, ambiente, cancellationToken);
        }

        private sealed class Barreira
        {
            private volatile Barrier? _barreira;

            public void Armar(int participantes) => _barreira = new Barrier(participantes);

            public void Aguardar(CancellationToken ct)
            {
                var b = _barreira;
                if (b is not null && !b.SignalAndWait(TimeSpan.FromSeconds(30), ct))
                    throw new TimeoutException("A outra requisição não chegou à barreira.");
            }
        }

        private readonly InfraestruturaFixture _infra;
        private readonly Barreira _barreira = new();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public PrazoLimpezaHttpE8bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, null);
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string? e8b) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:A1", "true");
            b.UseSetting("Features:E8b", e8b ?? string.Empty);
            foreach (var f in new[] { "E4", "E7", "E7b", "E1a", "P1", "E8" })
                b.UseSetting($"Features:{f}", e8b is null ? string.Empty : "true");
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IAplicacaoRepositorio>();
                s.AddScoped<IAplicacaoRepositorio>(sp => new RepositorioComBarreira(
                    new AplicacaoRepositorio(sp.GetRequiredService<EsteiraContext>()), _barreira));
            });
        });

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static async Task<string> SessaoAsync(WebApplicationFactory<Program> api, string sub, params string[] perfis)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", sub, perfis);
            var id = Guid.NewGuid().ToString("N");
            await api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            return id;
        }

        private static Task<HttpResponseMessage> PutAsync(WebApplicationFactory<Program> api, Guid id, string sessao, string corpoJson)
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/aplicacoes/{id}/prazo-limpeza");
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            pedido.Content = new StringContent(corpoJson, Encoding.UTF8, "application/json");
            return cliente.SendAsync(pedido, Ct);
        }

        private static async Task<JsonElement> CorpoAsync(HttpResponseMessage resposta)
        {
            using var doc = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync(Ct));
            return doc.RootElement.Clone();
        }

        private static async Task<string> CodigoDoErroAsync(HttpResponseMessage resposta)
            => (await CorpoAsync(resposta)).GetProperty("errors")[0].GetProperty("code").GetString()!;

        private async Task<Guid> AplicacaoAsync(params (string Sub, PapelAplicacao Papel)[] papeis)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = AplicacaoEntity.Criar("App", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
            ctx.Add(app);
            await ctx.SaveChangesAsync(Ct);
            foreach (var (sub, papel) in papeis)
                ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, papel));
            await ctx.SaveChangesAsync(Ct);
            return app.PublicId;
        }

        [Fact, DisplayName("4: MOR define o prazo (200 {prazoDias}), grava no banco e audita antes e depois")]
        public async Task Mor_Define()
        {
            var id = await AplicacaoAsync();
            var sessao = await SessaoAsync(_ligada, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");

            var resposta = await PutAsync(_ligada, id, sessao, """{ "prazoDias": 45 }""");

            resposta.StatusCode.Should().Be(HttpStatusCode.OK);
            (await CorpoAsync(resposta)).GetProperty("prazoDias").GetInt32().Should().Be(45);
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            (await ctx.Set<AplicacaoEntity>().AsNoTracking().SingleAsync(a => a.PublicId == id, Ct)).PrazoLimpezaDias.Should().Be(45);
            var auditoria = (await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking().Where(x => x.EntidadePublicId == id).ToListAsync(Ct))
                .Should().ContainSingle().Subject;
            (auditoria.Acao, auditoria.Entidade).Should().Be((AcaoAuditoria.Alterou, "Aplicacao"));
            (auditoria.Antes, auditoria.Depois).Should().Be((auditoria.Antes, auditoria.Depois)).And.NotBeNull();
            auditoria.Antes.Should().Contain("30");
            auditoria.Depois.Should().Contain("45");
        }

        [Fact, DisplayName("4: corpo sem o campo (ou nulo) restaura 30")]
        public async Task Mor_Restaura()
        {
            var id = await AplicacaoAsync();
            var sessao = await SessaoAsync(_ligada, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");
            (await PutAsync(_ligada, id, sessao, """{ "prazoDias": 90 }""")).StatusCode.Should().Be(HttpStatusCode.OK);

            var resposta = await PutAsync(_ligada, id, sessao, "{}");

            resposta.StatusCode.Should().Be(HttpStatusCode.OK);
            (await CorpoAsync(resposta)).GetProperty("prazoDias").GetInt32().Should().Be(30);
        }

        [Fact, DisplayName("4: corpo vazio (sem JSON) restaura 30 em vez de cair no 400 genérico do binding")]
        public async Task Mor_CorpoVazio_Restaura()
        {
            var id = await AplicacaoAsync();
            var sessao = await SessaoAsync(_ligada, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");
            (await PutAsync(_ligada, id, sessao, """{ "prazoDias": 90 }""")).StatusCode.Should().Be(HttpStatusCode.OK);

            var resposta = await PutAsync(_ligada, id, sessao, string.Empty);

            resposta.StatusCode.Should().Be(HttpStatusCode.OK);
            (await CorpoAsync(resposta)).GetProperty("prazoDias").GetInt32().Should().Be(30);
        }

        [Theory, DisplayName("4: fora de 7 a 365 ou não inteiro responde 400 aplicacao.prazo-limpeza-invalido")]
        [InlineData("6")]
        [InlineData("366")]
        [InlineData("45.5")]
        public async Task Invalido(string valor)
        {
            var id = await AplicacaoAsync();
            var sessao = await SessaoAsync(_ligada, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");

            var resposta = await PutAsync(_ligada, id, sessao, $$"""{ "prazoDias": {{valor}} }""");

            resposta.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodigoDoErroAsync(resposta)).Should().Be("aplicacao.prazo-limpeza-invalido");
        }

        [Fact, DisplayName("4: com papel e sem ser MOR responde 403; sem papel, 404")]
        public async Task Autorizacao()
        {
            var analista = $"sub-prazo-analista-{Guid.NewGuid():N}";
            var id = await AplicacaoAsync((analista, PapelAplicacao.Analista));

            var comoAnalista = await PutAsync(_ligada, id, await SessaoAsync(_ligada, analista), """{ "prazoDias": 45 }""");
            var semPapel = await PutAsync(_ligada, id, await SessaoAsync(_ligada, $"sub-prazo-estranho-{Guid.NewGuid():N}"), """{ "prazoDias": 45 }""");

            comoAnalista.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("11: Features:E8b ligada com Features:E8 desligada responde 404 na rota")]
        public async Task SemE8_404()
        {
            var id = await AplicacaoAsync();
            var semE8 = _ligada.WithWebHostBuilder(b => b.UseSetting("Features:E8", "false"));
            var sessao = await SessaoAsync(semE8, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");

            (await PutAsync(semE8, id, sessao, """{ "prazoDias": 45 }""")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("4: Aplicação inexistente responde 404")]
        public async Task Inexistente()
        {
            var sessao = await SessaoAsync(_ligada, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");

            (await PutAsync(_ligada, Guid.NewGuid(), sessao, """{ "prazoDias": 45 }""")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("11: Features:E8b ausente responde 404 na rota")]
        public async Task FlagDesligada()
        {
            var id = await AplicacaoAsync();
            var sessao = await SessaoAsync(_desligada, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");

            (await PutAsync(_desligada, id, sessao, """{ "prazoDias": 45 }""")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("4: dois PUT simultâneos com prazos diferentes -> um 200 e um 409 aplicacao.conflito")]
        public async Task Corrida_DoisPut()
        {
            var id = await AplicacaoAsync();
            var sessao = await SessaoAsync(_ligada, $"sub-mor-prazo-{Guid.NewGuid():N}", "mor");
            _barreira.Armar(2);
            try
            {
                var respostas = await Task.WhenAll(
                    PutAsync(_ligada, id, sessao, """{ "prazoDias": 45 }"""),
                    PutAsync(_ligada, id, sessao, """{ "prazoDias": 60 }"""));

                respostas.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
                (await CodigoDoErroAsync(respostas.Single(r => r.StatusCode == HttpStatusCode.Conflict))).Should().Be("aplicacao.conflito");
            }
            finally
            {
                _barreira.Armar(1);
            }
        }
    }
}
