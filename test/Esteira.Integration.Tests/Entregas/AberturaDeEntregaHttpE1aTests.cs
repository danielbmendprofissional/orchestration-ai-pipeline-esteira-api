using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E1a.3 (critérios 4 a 9): POST /api/v1/aplicacoes/{id}/entregas com sessão, PostgreSQL real e `Features:E1a`.
    [Trait("Fatia", "E1a")]
    public sealed class AberturaDeEntregaHttpE1aTests : IClassFixture<ApiDeTeste>
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | Fatia | Título | Repositório | Risco | Depende de |
            |---|---|---|---|---|---|
            | feito | B2 | Primeira | api | baixo | — |
            | feito | B3 | [Segunda](specs/b3.md) | api | alto | B2 |
            | feito | B5 | [Sem flag](specs/b5.md) | api | baixo | — |
            | — | B4 | Em andamento | api | baixo | — |
            """;

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public AberturaDeEntregaHttpE1aTests(ApiDeTeste api, InfraestruturaFixture infra)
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
                    .Returns(ci => Task.FromResult(Result<string?>.Sucesso(ci.ArgAt<string>(2) switch
                    {
                        "specs/README.md" => Mapa,
                        "specs/b3.md" => "# B3 — Segunda\n\nrisco: alto\nbase: x\nflag: sim\n",
                        "specs/b5.md" => "# B5 — Sem flag\n\nrisco: baixo\nbase: x\nflag: não\n",
                        _ => null,
                    })));
                gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([])));
                gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([])));
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);
            });
        });

        // Aplicação com workspace, dois Projetos de API e a pessoa `sub` com o papel pedido.
        private async Task<(Guid App, ProjetoEntity P0, ProjetoEntity P1)> CenaAsync(string sub, PapelAplicacao? papel = PapelAplicacao.Membro)
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            ctx.Add(PessoaEntity.Criar(sub, "Beltrana", "b@x.com", DateTime.UtcNow));
            foreach (var projeto in c.Projetos)
                ctx.Add(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Qa).Value);
            if (papel is { } p)
                ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, p));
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

        private static Task<HttpResponseMessage> PostAsync(WebApplicationFactory<Program> api, Guid app, string json, string sessao)
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/aplicacoes/{app}/entregas")
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            return cliente.SendAsync(pedido, Ct);
        }

        private static string Corpo(string nome, params (Guid Projeto, string Tipo, string[] Fatias)[] fluxos) => JsonSerializer.Serialize(new
        {
            nome,
            fluxos = fluxos.Select(f => new { projetoId = f.Projeto, tipoMudanca = f.Tipo, fatias = f.Fatias }),
        });

        private static async Task<string> CodigoAsync(HttpResponseMessage r)
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            return doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString()!;
        }

        [Fact, DisplayName("4: Membro abre a Entrega: 201 + Location, Nome gravado, um Fluxo por Projeto com o tipo e as Fatias do servidor")]
        public async Task AbreComSucesso()
        {
            var sub = $"sub-ae-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);

            var r = await PostAsync(_ligada, app, Corpo("  Sprint 42 ",
                (p0.PublicId, "minor", ["B2", "B5"]), (p1.PublicId, "major", ["B2", "B5"])), await SessaoAsync(_ligada, sub));

            r.StatusCode.Should().Be(HttpStatusCode.Created, await r.Content.ReadAsStringAsync(Ct));
            var location = r.Headers.Location!.ToString();
            location.Should().StartWith("/api/v1/entregas/");
            var id = Guid.Parse(location["/api/v1/entregas/".Length..]);
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            var entrega = await ctx.Set<EntregaEntity>().AsNoTracking().Include(e => e.Fluxos).ThenInclude(f => f.Fatias).SingleAsync(e => e.PublicId == id, Ct);
            entrega.Nome.Should().Be("Sprint 42");
            entrega.Fluxos.Should().HaveCount(2);
            entrega.Fluxos.Single(f => f.ProjetoId == p0.Id).TipoMudanca.Should().Be(TipoMudanca.Minor);
            entrega.Fluxos.Single(f => f.ProjetoId == p1.Id).TipoMudanca.Should().Be(TipoMudanca.Major);
            entrega.Fluxos[0].Fatias.Select(f => (f.CodigoFatia, f.ComFlag)).Should().BeEquivalentTo([("B2", true), ("B5", false)]);
        }

        [Fact, DisplayName("2: Features:E1a ausente responde 404 na abertura")]
        public async Task FlagDesligada()
        {
            var sub = $"sub-ae-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);

            (await PostAsync(_desligada, app, Corpo("N", (p0.PublicId, "minor", ["B2"]), (p1.PublicId, "minor", ["B2"])), await SessaoAsync(_desligada, sub)))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("5: papel que não é Membro responde 403 entrega.sem-permissao; sem papel, 404")]
        public async Task Permissoes()
        {
            var sub = $"sub-ae-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub, PapelAplicacao.Analista);
            var corpo = Corpo("N", (p0.PublicId, "minor", ["B2"]), (p1.PublicId, "minor", ["B2"]));

            var r = await PostAsync(_ligada, app, corpo, await SessaoAsync(_ligada, sub));
            r.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoAsync(r)).Should().Be("entrega.sem-permissao");

            (await PostAsync(_ligada, app, corpo, await SessaoAsync(_ligada, "sub-estranho-ae")))
                .StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("6, 7, 8, 9: nome inválido e sem Fatias (422), Fatia inexistente/não Pronta, projeto incompleto e Fatia sem flag obrigatória")]
        public async Task Recusas()
        {
            var sub = $"sub-ae-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);
            var sessao = await SessaoAsync(_ligada, sub);
            var ambos = new[] { "B2", "B5" };

            async Task<(HttpStatusCode, string)> Tenta(string json)
            {
                var r = await PostAsync(_ligada, app, json, sessao);
                return (r.StatusCode, await CodigoAsync(r));
            }

            (await Tenta(Corpo("", (p0.PublicId, "minor", ambos), (p1.PublicId, "minor", ambos)))).Should().Be((HttpStatusCode.UnprocessableEntity, "entrega.nome-invalido"));
            (await Tenta(Corpo("N"))).Should().Be((HttpStatusCode.UnprocessableEntity, "entrega.sem-fatias"));
            (await Tenta(Corpo("N", (p0.PublicId, "minor", ["B2", "Q9"]), (p1.PublicId, "minor", ["B2", "Q9"]))))
                .Should().Be((HttpStatusCode.UnprocessableEntity, "entrega.fatia-inexistente"));
            (await Tenta(Corpo("N", (p0.PublicId, "minor", ["B4", "B5"]), (p1.PublicId, "minor", ["B4", "B5"]))))
                .Should().Be((HttpStatusCode.UnprocessableEntity, "entrega.fatia-nao-pronta"));
            (await Tenta(Corpo("N", (p0.PublicId, "minor", ambos)))).Should().Be((HttpStatusCode.UnprocessableEntity, "entrega.fatia-projeto-incompleto"));
            (await Tenta(Corpo("N", (p0.PublicId, "minor", ["B2"]), (p1.PublicId, "minor", ["B2"]))))
                .Should().Be((HttpStatusCode.UnprocessableEntity, "entrega.fatia-sem-flag-obrigatoria"));
        }
    }
}
