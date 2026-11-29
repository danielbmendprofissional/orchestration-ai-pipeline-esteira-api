using System.ComponentModel;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Esteira.Integration.Tests.Fatias
{
    // P2c.2 na borda HTTP: POST .../reabrir com sessão simulada, banco real e IPainelDeFatias falso (o GitLab nunca é chamado).
    [Trait("Fatia", "P2c")]
    public sealed class ReabrirHttpTests : IClassFixture<ApiDeTeste>
    {
        private sealed class PainelFalso : IPainelDeFatias
        {
            public Dictionary<string, ResultadoDoPainel> Resultados { get; } = [];

            public Task<ResultadoDoPainel> ObterAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default)
                => Task.FromResult(Resultados[aplicacao.Chave]);

            public Task<IReadOnlyList<ResultadoDoPainel>> ObterAsync(IReadOnlyList<AplicacaoDoPainel> aplicacoes, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<ResultadoDoPainel>>(aplicacoes.Select(a => Resultados[a.Chave]).ToList());

            public Task<ResultadoDoPainel> ObterFrescoAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default)
                => Task.FromResult(Resultados[aplicacao.Chave]);

            public Task<Result> AtualizarAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default)
                => Task.FromResult(Result.Sucesso());
        }

        private static readonly DateTimeOffset Agora = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        private readonly InfraestruturaFixture _infra;
        private readonly PainelFalso _painel = new();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public ReabrirHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, null);
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string? p2) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:A1", "true");
            b.UseSetting("Features:P1", "true");
            b.UseSetting("Features:P2", p2 ?? string.Empty);
            b.UseSetting("Review:UrlModelo", "https://{fatia}.preview.exemplo.com");
            b.UseSetting("GitLab:Url", "https://gitlab.exemplo.com");
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IPainelDeFatias>();
                s.AddSingleton<IPainelDeFatias>(_painel);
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

        private static Task<HttpResponseMessage> PostAsync(WebApplicationFactory<Program> api, string url, string sessao)
        {
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Post, url);
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            return cliente.SendAsync(pedido, Ct);
        }

        private static async Task<JsonElement> CorpoAsync(HttpResponseMessage resposta)
        {
            using var doc = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync(Ct));
            return doc.RootElement.Clone();
        }

        private static async Task<string> CodigoDoErroAsync(HttpResponseMessage r)
            => (await CorpoAsync(r)).GetProperty("errors")[0].GetProperty("code").GetString()!;

        private async Task<Guid> AplicacaoAsync(string nome, params (string Sub, PapelAplicacao Papel)[] papeis)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var grupo = $"g{Guid.NewGuid():N}"[..10];
            var app = AplicacaoEntity.Criar(nome, ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), grupo).Value;
            app.DefinirWorkspace(ContextoDoCadastro.IdUnico(), $"{grupo}/{nome}-workspace");
            ctx.Add(app);
            await ctx.SaveChangesAsync(Ct);
            ctx.Add(ProjetoEntity.Criar(app.Id, ContextoDoCadastro.IdUnico(), $"{grupo}/{nome}-api", $"{nome}-api", Stack.Dotnet));
            ctx.Add(ProjetoEntity.Criar(app.Id, ContextoDoCadastro.IdUnico(), $"{grupo}/{nome}-frontend", $"{nome}-frontend", Stack.Angular));
            foreach (var amb in Enum.GetValues<AmbientePolitica>())
                ctx.Add(PoliticaSeveridadeEntity.Padrao(app.Id, amb));
            foreach (var (sub, papel) in papeis)
            {
                if (!await ctx.Set<PessoaEntity>().AnyAsync(p => p.Sub == sub, Ct))
                    ctx.Add(PessoaEntity.Criar(sub, $"Pessoa {sub[^4..]}", $"{sub}@x.com", DateTime.UtcNow));
                ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, papel));
            }
            await ctx.SaveChangesAsync(Ct);
            return app.PublicId;
        }

        // Fatia `P2c` Em revisão em correção: MR fechada !2 e !4 na API e !7 no front.
        private void ProgramarEmCorrecao(Guid app, bool emCorrecao = true, string estadoDasMrs = "closed")
        {
            var mrs = new[]
            {
                new MrDaGaveta(RepositorioFatia.Api, 2, "P2c — T", estadoDasMrs, "feature/p2c-t", null),
                new MrDaGaveta(RepositorioFatia.Api, 4, "P2c — T", estadoDasMrs, "feature/p2c-t", null),
                new MrDaGaveta(RepositorioFatia.Frontend, 7, "P2c — T", estadoDasMrs, "feature/p2c-t", null),
            };
            var fatia = new FatiaLida("P2c", "Título", "—", true, [RepositorioFatia.Api, RepositorioFatia.Frontend], "alto", true, "specs/x/p2c.md", 7,
                new ResultadoDeEstado(EstadoDaFatia.EmRevisao, "em correção", emCorrecao, false), false, new DetalheDaFatia(null, null, [], [], mrs));
            _painel.Resultados[app.ToString()] = new ResultadoDoPainel(app.ToString(), SituacaoDoPainel.Ok, [fatia], Agora, false, null);
        }

        private static string Rota(Guid app) => $"/api/v1/aplicacoes/{app}/fatias/P2c/reabrir";

        [Fact, DisplayName("5: Features:P2 ausente responde 404, mesmo para MOR")]
        public async Task Flag_desligada_404()
        {
            var app = await AplicacaoAsync("reabrir-flag");
            ProgramarEmCorrecao(app);

            (await PostAsync(_desligada, Rota(app), await SessaoAsync(_desligada, "sub-mor-p2c", "mor"))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("5: sem papel na Aplicação é 404; com papel mas sem a operação é 403 acesso.papel-insuficiente")]
        public async Task Sem_papel_404_e_sem_operacao_403()
        {
            var membro = $"sub-p2c-{Guid.NewGuid():N}";
            var app = await AplicacaoAsync("reabrir-papeis", (membro, PapelAplicacao.Membro));
            ProgramarEmCorrecao(app);

            var estranho = await PostAsync(_ligada, Rota(app), await SessaoAsync(_ligada, "sub-estranho-p2c"));
            var semOperacao = await PostAsync(_ligada, Rota(app), await SessaoAsync(_ligada, membro));

            estranho.StatusCode.Should().Be(HttpStatusCode.NotFound);
            semOperacao.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoDoErroAsync(semOperacao)).Should().Be("acesso.papel-insuficiente");
        }

        [Fact, DisplayName("4/8: Aprovador técnico recebe 202 com uma Ação reabrir por repositório (MR fechada de maior iid); repetir devolve as mesmas Ações")]
        public async Task Reabrir_202_e_duplo_clique()
        {
            var aprovador = $"sub-p2c-{Guid.NewGuid():N}";
            var app = await AplicacaoAsync("reabrir-ok", (aprovador, PapelAplicacao.AprovadorTecnico));
            ProgramarEmCorrecao(app);
            var sessao = await SessaoAsync(_ligada, aprovador);

            var ok = await PostAsync(_ligada, Rota(app), sessao);
            var repetida = await PostAsync(_ligada, Rota(app), sessao);

            ok.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var acoes = (await CorpoAsync(ok)).GetProperty("acoes").EnumerateArray().ToList();
            acoes.Select(a => a.GetProperty("repositorio").GetString()).Should().Equal("api", "frontend");
            acoes.Select(a => a.GetProperty("mrIid").GetInt64()).Should().Equal(4, 7);
            acoes.Should().OnlyContain(a => a.GetProperty("tipo").GetString() == "reabrir" && a.GetProperty("estado").GetString() == "pedida");
            repetida.StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await CorpoAsync(repetida)).GetProperty("acoes").EnumerateArray().Select(a => a.GetProperty("id").GetGuid())
                .Should().Equal(acoes.Select(a => a.GetProperty("id").GetGuid()));
        }

        [Theory, DisplayName("5: Fatia que não está em correção, ou sem MR fechada, é 409 fatia.sem-mr-fechada")]
        [InlineData(false, "closed")]
        [InlineData(true, "merged")]
        public async Task Sem_mr_fechada_409(bool emCorrecao, string estadoDasMrs)
        {
            var aprovador = $"sub-p2c-{Guid.NewGuid():N}";
            var app = await AplicacaoAsync($"reabrir-409-{emCorrecao}-{estadoDasMrs}", (aprovador, PapelAplicacao.AprovadorTecnico));
            ProgramarEmCorrecao(app, emCorrecao, estadoDasMrs);

            var r = await PostAsync(_ligada, Rota(app), await SessaoAsync(_ligada, aprovador));

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoDoErroAsync(r)).Should().Be("fatia.sem-mr-fechada");
        }
    }
}
