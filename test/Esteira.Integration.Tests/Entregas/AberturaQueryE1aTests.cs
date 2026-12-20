using System.ComponentModel;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E1a.2 (critérios 1 e 2): leitura da Abertura no banco (maior versão, dependências do cadastro) e na borda HTTP, com `Features:E1a`.
    [Trait("Fatia", "E1a")]
    public sealed class AberturaQueryE1aTests : IClassFixture<ApiDeTeste>
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | Fatia | Título | Repositório | Risco | Depende de |
            |---|---|---|---|---|---|
            | feito | B2 | Primeira | api | baixo | — |
            | feito | B3 | [Segunda](specs/b3.md) | api | alto | B2 |
            | — | B4 | Em andamento | api | baixo | — |
            """;

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public AberturaQueryE1aTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, null);
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static WebApplicationFactory<Program> Com(ApiDeTeste api, string? e1a) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:A1", "true");
            b.UseSetting("Features:E1a", e1a ?? string.Empty);
            b.ConfigureTestServices(s =>
            {
                var gitlab = Substitute.For<IGitLab>();
                gitlab.ObterArquivoAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(ci => Task.FromResult(Result<string?>.Sucesso(ci.ArgAt<string>(2) switch { "specs/README.md" => Mapa, "specs/b3.md" => "# B3 — Segunda\n\nrisco: alto\nbase: x\nflag: sim\n", _ => null })));
                gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([])));
                gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([])));
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);
            });
        });

        // Aplicação com workspace, dois Projetos de API (p1 depende de p0), papel Membro para `sub`, versões 1.2.0 e 1.10.0 em p0.
        private async Task<(Guid App, ProjetoEntity P0, ProjetoEntity P1)> CenaAsync(string sub)
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.Membro));
            ctx.Add(DependenciaProjetoEntity.Criar(c.Projetos[1].Id, c.Projetos[0].Id).Value);
            await ctx.SaveChangesAsync(Ct);

            var f0 = await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo(0).PublicId, Ct);
            f0!.AtribuirVersao(VersaoPublicada.Criar("1.2.0").Value).IsSuccess.Should().BeTrue();
            var outra = EntregaEntity.Abrir(app, c.Pessoa,
                [new FluxoDaEntrega(c.Projetos[0], true, TipoMudanca.Minor, [new FatiaDaEntrega("Z9", true)])], CenarioDeEntrega.T0).Value;
            await new EntregaRepositorio(ctx).AdicionarAsync(outra, Ct);
            await ctx.SaveChangesAsync(Ct);
            outra.Fluxos[0].AtribuirVersao(VersaoPublicada.Criar("1.10.0").Value).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            return (app.PublicId, c.Projetos[0], c.Projetos[1]);
        }

        private static async Task<string> SessaoAsync(WebApplicationFactory<Program> api, string sub)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", sub, []);
            var id = Guid.NewGuid().ToString("N");
            await api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            return id;
        }

        private static Task<HttpResponseMessage> GetAsync(WebApplicationFactory<Program> api, string url, string sessao)
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Get, url);
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            return cliente.SendAsync(pedido, Ct);
        }

        [Fact, DisplayName("1: Membro lê a Abertura: Projetos com maior versão (numérica) e dependeDe, Prontas com flag/dependeDe e podeAbrir")]
        public async Task LeituraDaAbertura()
        {
            var sub = $"sub-ab-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);

            var r = await GetAsync(_ligada, $"/api/v1/aplicacoes/{app}/abertura", await SessaoAsync(_ligada, sub));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            var corpo = doc.RootElement;
            var projetos = corpo.GetProperty("projetos").EnumerateArray().ToList();
            var j0 = projetos.Single(p => p.GetProperty("id").GetGuid() == p0.PublicId);
            j0.GetProperty("versaoEmProducao").GetString().Should().Be("1.10.0");
            j0.GetProperty("repositorio").GetString().Should().Be("api");
            var j1 = projetos.Single(p => p.GetProperty("id").GetGuid() == p1.PublicId);
            (j1.TryGetProperty("versaoEmProducao", out var v) ? v.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
            j1.GetProperty("dependeDe").EnumerateArray().Select(x => x.GetGuid()).Should().Equal(p0.PublicId);
            var fatias = corpo.GetProperty("fatias").EnumerateArray().ToList();
            fatias.Select(f => f.GetProperty("codigo").GetString()).Should().Equal("B2", "B3");
            fatias[1].GetProperty("dependeDe").EnumerateArray().Select(x => x.GetString()).Should().Equal("B2");
            fatias[1].GetProperty("risco").GetString().Should().Be("alto");
            fatias[1].GetProperty("projetos").EnumerateArray().Select(x => x.GetGuid()).Should().BeEquivalentTo([p0.PublicId, p1.PublicId]);
            corpo.GetProperty("permissoes").GetProperty("podeAbrir").GetBoolean().Should().BeTrue();
        }

        [Fact, DisplayName("2: Features:E1a ausente responde 404 na leitura da Abertura")]
        public async Task FlagDesligada()
        {
            var sub = $"sub-ab-{Guid.NewGuid():N}";
            var (app, _, _) = await CenaAsync(sub);

            (await GetAsync(_desligada, $"/api/v1/aplicacoes/{app}/abertura", await SessaoAsync(_desligada, sub)))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("1: sem papel na Aplicação responde 404 aplicacao.nao-encontrada")]
        public async Task SemPapel()
        {
            var (app, _, _) = await CenaAsync($"sub-ab-{Guid.NewGuid():N}");

            var r = await GetAsync(_ligada, $"/api/v1/aplicacoes/{app}/abertura", await SessaoAsync(_ligada, "sub-estranho-ab"));

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be("aplicacao.nao-encontrada");
        }
    }
}
