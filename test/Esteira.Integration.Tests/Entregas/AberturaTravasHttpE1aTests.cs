using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Fatias;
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
    // E1a.4 (critérios 10, 11, 12 e 16): travas da Abertura por HTTP com PostgreSQL real e a corrida entre duas aberturas com barreira.
    [Trait("Fatia", "E1a")]
    public sealed class AberturaTravasHttpE1aTests : IClassFixture<ApiDeTeste>
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | Fatia | Título | Repositório | Risco | Depende de |
            |---|---|---|---|---|---|
            | feito | B2 | Primeira | api | baixo | — |
            | feito | B6 | Depende de ausente | api | baixo | B4 |
            | feito | B7 | Depende de pronta | api | baixo | B2 |
            | — | B4 | Em andamento | api | baixo | — |
            """;

        private const string MapaComLimpeza = """
            ## Mapa de fatias

            | Status | Fatia | Título | Repositório | Risco | Depende de |
            |---|---|---|---|---|---|
            | feito | B2 | Primeira | api | baixo | — |
            | feito | B9 | [Sem flag](specs/b9.md) | api | baixo | — |
            | — | B9-L | Limpar B9 | api | baixo | B9 |
            """;

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _padrao;
        private readonly WebApplicationFactory<Program> _comLimpeza;
        private readonly WebApplicationFactory<Program> _comBarreira;
        private readonly Barreira _barreira = new(2);

        public AberturaTravasHttpE1aTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _padrao = Com(api, Mapa, null);
            _comLimpeza = Com(api, MapaComLimpeza, null);
            _comBarreira = Com(api, Mapa, _barreira);
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // A Barreira segura cada chamada de `ListarAsync` (a checagem prévia da Abertura) até as duas aberturas chegarem nela:
        // as duas passam pela checagem sem ver a outra e só o bloqueio da Aplicação, dentro da transação, decide.
        private sealed class Barreira(int participantes)
        {
            private readonly TaskCompletionSource _todos = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _chegaram;

            public Task EsperarAsync()
            {
                if (Interlocked.Increment(ref _chegaram) >= participantes)
                    _todos.TrySetResult();
                return _todos.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }

        private sealed class EntregasComBarreira(IEntregasDasFatiasQuery interna, Barreira barreira) : IEntregasDasFatiasQuery
        {
            public async Task<IReadOnlyDictionary<string, Guid>> ListarAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
            {
                var lido = await interna.ListarAsync(aplicacaoPublicId, cancellationToken);
                await barreira.EsperarAsync();
                return lido;
            }
        }

        private static WebApplicationFactory<Program> Com(ApiDeTeste api, string mapa, Barreira? barreira) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:A1", "true");
            b.UseSetting("Features:E1a", "true");
            b.ConfigureTestServices(s =>
            {
                var gitlab = Substitute.For<IGitLab>();
                gitlab.ObterArquivoAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                    .Returns(ci => Task.FromResult(Result<string?>.Sucesso(ci.ArgAt<string>(2) switch
                    {
                        "specs/README.md" => mapa,
                        "specs/b9.md" => "# B9 — Sem flag\n\nrisco: baixo\nbase: x\nflag: não\n",
                        _ => null,
                    })));
                gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([])));
                gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                    .Returns(Task.FromResult(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([])));
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);

                if (barreira is not null)
                {
                    s.RemoveAll<IEntregasDasFatiasQuery>();
                    s.AddScoped<IEntregasDasFatiasQuery>(sp =>
                        new EntregasComBarreira(ActivatorUtilities.CreateInstance<EntregasDasFatiasQuery>(sp), barreira));
                }
            });
        });

        private async Task<(Guid App, ProjetoEntity P0, ProjetoEntity P1)> CenaAsync(string sub)
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            ctx.Add(PessoaEntity.Criar(sub, "Beltrana", "b@x.com", DateTime.UtcNow));
            foreach (var projeto in c.Projetos)
                ctx.Add(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Qa).Value);
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.Membro));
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

        private static string Corpo(string nome, ProjetoEntity p0, ProjetoEntity p1, params string[] fatias) => JsonSerializer.Serialize(new
        {
            nome,
            fluxos = new[] { p0, p1 }.Select(p => new { projetoId = p.PublicId, tipoMudanca = "minor", fatias }),
        });

        private static async Task<string> CodigoAsync(HttpResponseMessage r)
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            return doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString()!;
        }

        [Fact, DisplayName("10: Fatia que depende de outra que não está Pronta, em Entrega nem feita: 422 dependencia-ausente; dependência pronta passa")]
        public async Task Dependencia()
        {
            var sub = $"sub-at-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);
            var sessao = await SessaoAsync(_padrao, sub);

            var ausente = await PostAsync(_padrao, app, Corpo("N", p0, p1, "B6"), sessao);
            ausente.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(ausente)).Should().Be("entrega.dependencia-ausente");

            var pronta = await PostAsync(_padrao, app, Corpo("N", p0, p1, "B7"), sessao);
            pronta.StatusCode.Should().Be(HttpStatusCode.Created, await pronta.Content.ReadAsStringAsync(Ct));
        }

        [Fact, DisplayName("11: Projeto com limpeza <código>-L de Fatia sem flag ainda não feita: 422 projeto-com-limpeza-pendente")]
        public async Task LimpezaPendente()
        {
            var sub = $"sub-at-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);

            var r = await PostAsync(_comLimpeza, app, Corpo("N", p0, p1, "B2", "B9"), await SessaoAsync(_comLimpeza, sub));

            r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(r)).Should().Be("entrega.projeto-com-limpeza-pendente");
        }

        [Fact, DisplayName("12: Fatia já numa Entrega aberta: 409 fatia-em-entrega")]
        public async Task FatiaEmEntrega()
        {
            var sub = $"sub-at-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);
            var sessao = await SessaoAsync(_padrao, sub);

            (await PostAsync(_padrao, app, Corpo("Primeira", p0, p1, "B2"), sessao)).StatusCode.Should().Be(HttpStatusCode.Created);
            var segunda = await PostAsync(_padrao, app, Corpo("Segunda", p0, p1, "B2"), sessao);

            segunda.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(segunda)).Should().Be("entrega.fatia-em-entrega");
        }

        [Fact, DisplayName("16: duas aberturas simultâneas com a mesma Fatia: uma 201, a outra 409 fatia-em-entrega, nunca 500")]
        public async Task Corrida()
        {
            var sub = $"sub-at-{Guid.NewGuid():N}";
            var (app, p0, p1) = await CenaAsync(sub);
            var sessao = await SessaoAsync(_comBarreira, sub);

            var respostas = await Task.WhenAll(
                Task.Run(() => PostAsync(_comBarreira, app, Corpo("Um", p0, p1, "B2"), sessao), Ct),
                Task.Run(() => PostAsync(_comBarreira, app, Corpo("Dois", p0, p1, "B2"), sessao), Ct));

            respostas.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict]);
            var perdedora = respostas.Single(r => r.StatusCode == HttpStatusCode.Conflict);
            (await CodigoAsync(perdedora)).Should().Be("entrega.fatia-em-entrega");

            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            var entregas = await ctx.Set<EntregaEntity>().AsNoTracking()
                .Where(e => ctx.Set<AplicacaoEntity>().Any(a => a.Id == e.AplicacaoId && a.PublicId == app) && (e.Nome == "Um" || e.Nome == "Dois"))
                .ToListAsync(Ct);
            entregas.Should().ContainSingle();
        }
    }
}
