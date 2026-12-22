using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Aplicacoes;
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
    // E3c.2 (spec 16, critérios 1, 2, 4-7): POST /aplicacoes/{id}/hotfixes por HTTP, com PostgreSQL real e IGitLab falso.
    [Trait("Fatia", "E3c")]
    public sealed class PedirHotfixHttpE3cTests : IClassFixture<ApiDeTeste>
    {
        private static readonly string[] Flags = ["P1", "E1a", "E1c", "E3", "E3c"];

        // Segura quem chega até os dois chegarem; passados 5 s solta.
        private sealed class Barreira(int participantes)
        {
            private readonly TaskCompletionSource _todos = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _chegaram;
            public int Chegaram => _chegaram;

            public async Task EsperarAsync()
            {
                if (Interlocked.Increment(ref _chegaram) >= participantes)
                    _todos.TrySetResult();
                await Task.WhenAny(_todos.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            }
        }

        private sealed class Controle
        {
            public volatile Barreira? DepoisDeLerPessoa;
            public bool GitLabFora;
            public readonly ConcurrentBag<(string Titulo, long Iid)> Issues = [];
            public long ProximaIssue = 500;
        }

        private sealed class PessoasComBarreira(IPessoaRepositorio interno, Controle controle) : IPessoaRepositorio
        {
            public async Task<PessoaEntity?> ObterPorSubAsync(string sub, CancellationToken cancellationToken = default)
            {
                var pessoa = await interno.ObterPorSubAsync(sub, cancellationToken);
                if (controle.DepoisDeLerPessoa is { } b) await b.EsperarAsync();
                return pessoa;
            }

            public Task<PessoaEntity?> ObterPorIdAsync(long id, CancellationToken cancellationToken = default) => interno.ObterPorIdAsync(id, cancellationToken);

            public Task AdicionarAsync(PessoaEntity pessoa, CancellationToken cancellationToken = default) => interno.AdicionarAsync(pessoa, cancellationToken);
        }

        private readonly InfraestruturaFixture _infra;
        private readonly ApiDeTeste _base;
        private readonly Controle _c = new();
        private readonly WebApplicationFactory<Program> _api;

        public PedirHotfixHttpE3cTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _base = api;
            _api = Com(null);
        }

        private WebApplicationFactory<Program> Com(string? desligada) => _base.WithWebHostBuilder(b =>
        {
            foreach (var f in Flags.Append("A1"))
                b.UseSetting($"Features:{f}", f == desligada ? string.Empty : "true");
            b.UseSetting("GitLab:Url", "https://gitlab.exemplo.com");
            b.ConfigureTestServices(s =>
            {
                var gitlab = Substitute.For<IGitLab>();
                gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(async _ =>
                {
                    // Enxerga o que existe agora e demora a devolver: sem serializar o listar+criar+gravar os dois criariam issue.
                    IReadOnlyList<IssueGitLabDto> lista = [.. _c.Issues.Select(i => new IssueGitLabDto(i.Iid, i.Titulo, "opened", ["ready-for-human"]))];
                    await Task.Delay(300);
                    return Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(lista);
                });
                gitlab.CriarIssueAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                    .Returns(ci =>
                    {
                        if (_c.GitLabFora)
                            return Task.FromResult(Result<long>.Falha(new Erro("gitlab.indisponivel", "x", TipoErro.Failure)));
                        var numero = Interlocked.Increment(ref _c.ProximaIssue);
                        _c.Issues.Add((ci.ArgAt<string>(2), numero));
                        return Task.FromResult(Result<long>.Sucesso(numero));
                    });
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);

                s.RemoveAll<IPessoaRepositorio>();
                s.AddScoped<IPessoaRepositorio>(sp => new PessoasComBarreira(ActivatorUtilities.CreateInstance<PessoaRepositorio>(sp), _c));
            });
        });

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed record Cena(Guid App, long AplicacaoId, ProjetoEntity Projeto, string Membro);

        private async Task<Cena> CenaAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra);
            var sub = $"sub-hf-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            ctx.Add(PessoaEntity.Criar(sub, "Pessoa", $"{sub}@x.com", DateTime.UtcNow));
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.Membro));
            await ctx.SaveChangesAsync(Ct);
            return new Cena(app.PublicId, app.Id, c.Projetos[0], sub);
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

        private static Task<HttpResponseMessage> PedirAsync(WebApplicationFactory<Program> api, Cena c, string sessao, string motivo, string executor = "agente")
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/aplicacoes/{c.App}/hotfixes")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { projetoId = c.Projeto.PublicId, motivo, executor }), Encoding.UTF8, "application/json")
            };
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            return Task.Run(() => cliente.SendAsync(pedido, Ct), Ct);
        }

        private async Task<List<PedidoDeHotfixEntity>> PedidosAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            return await ctx.Set<PedidoDeHotfixEntity>().Where(p => p.AplicacaoId == c.AplicacaoId).ToListAsync(Ct);
        }

        [Fact, DisplayName("1: o Membro pede o hotfix: 200 com a issue e o pedido gravado")]
        public async Task Pede()
        {
            var c = await CenaAsync();

            var r = await PedirAsync(_api, c, await SessaoAsync(_api, c.Membro), "Login quebrado");

            var texto = await r.Content.ReadAsStringAsync(Ct);
            r.StatusCode.Should().Be(HttpStatusCode.OK, texto);
            using var doc = JsonDocument.Parse(texto);
            var corpo = doc.RootElement;
            var issue = corpo.GetProperty("issue").GetInt64();
            corpo.GetProperty("linkIssue").GetString().Should().Be($"https://gitlab.exemplo.com/g/app-workspace/-/issues/{issue}");
            corpo.GetProperty("projetoId").GetGuid().Should().Be(c.Projeto.PublicId);
            corpo.GetProperty("motivo").GetString().Should().Be("Login quebrado");
            corpo.GetProperty("executor").GetString().Should().Be("agente");
            var gravado = (await PedidosAsync(c)).Should().ContainSingle().Subject;
            (gravado.IssueNumero, gravado.ProjetoId, gravado.Motivo).Should().Be((issue, c.Projeto.Id, "Login quebrado"));
        }

        [Theory, DisplayName("2: motivo ou executor inválido: 400, sem issue")]
        [InlineData("", "agente", "hotfix.motivo-invalido")]
        [InlineData("a\nb", "agente", "hotfix.motivo-invalido")]
        [InlineData("Login", "robo", "hotfix.executor-invalido")]
        public async Task Invalido(string motivo, string executor, string codigo)
        {
            var c = await CenaAsync();

            var r = await PedirAsync(_api, c, await SessaoAsync(_api, c.Membro), motivo, executor);

            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(codigo);
            _c.Issues.Should().BeEmpty();
        }

        [Fact, DisplayName("5: GitLab falha ao criar a issue: erro e nenhum pedido")]
        public async Task GitLabFora()
        {
            var c = await CenaAsync();
            _c.GitLabFora = true;

            var r = await PedirAsync(_api, c, await SessaoAsync(_api, c.Membro), "Login quebrado");

            r.IsSuccessStatusCode.Should().BeFalse();
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("gitlab.indisponivel");
            (await PedidosAsync(c)).Should().BeEmpty();
        }

        [Fact, DisplayName("6: dois pedidos iguais simultâneos: uma só issue e um só pedido, nunca 500")]
        public async Task Simultaneos()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_api, c.Membro);
            var barreira = new Barreira(2);
            _c.DepoisDeLerPessoa = barreira;

            var r = await Task.WhenAll(PedirAsync(_api, c, sessao, "Login quebrado"), PedirAsync(_api, c, sessao, "Login quebrado"));
            _c.DepoisDeLerPessoa = null;

            barreira.Chegaram.Should().Be(2);
            r.Select(x => x.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
            _c.Issues.Should().ContainSingle();
            (await PedidosAsync(c)).Should().ContainSingle();
        }

        [Theory, DisplayName("Flag: com E3c ou qualquer dependência desligada a rota responde 404 e nada é criado")]
        [InlineData("E3c")]
        [InlineData("P1")]
        [InlineData("E1a")]
        [InlineData("E1c")]
        [InlineData("E3")]
        public async Task FlagDesligada(string flag)
        {
            var c = await CenaAsync();
            using var api = Com(flag);

            var r = await PedirAsync(api, c, await SessaoAsync(api, c.Membro), "Login quebrado");

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            _c.Issues.Should().BeEmpty();
        }
    }
}
