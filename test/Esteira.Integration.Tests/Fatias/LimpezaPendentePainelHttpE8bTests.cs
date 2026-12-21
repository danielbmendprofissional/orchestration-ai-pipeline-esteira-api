using System.ComponentModel;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Entregas;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Esteira.Integration.Tests.Fatias
{
    // E8b.3 (critérios 1, 2, 3, 11) na borda HTTP, PostgreSQL real: GET /fatias com Fatias excluídas das duas tabelas (FatiaExcluida e LiberacaoDaFatia).
    [Trait("Fatia", "E8b")]
    [Collection("LeitorDeFlags")]
    public sealed class LimpezaPendentePainelHttpE8bTests : IClassFixture<ApiDeTeste>
    {
        private sealed class PainelFalso : IPainelDeFatias
        {
            public Dictionary<string, ResultadoDoPainel> Resultados { get; } = [];

            public Task<ResultadoDoPainel> ObterAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default)
                => Task.FromResult(Resultados[aplicacao.Chave]);

            public Task<IReadOnlyList<ResultadoDoPainel>> ObterAsync(IReadOnlyList<AplicacaoDoPainel> aplicacoes, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<ResultadoDoPainel>>(aplicacoes.Where(a => Resultados.ContainsKey(a.Chave)).Select(a => Resultados[a.Chave]).ToList());

            public Task<ResultadoDoPainel> ObterFrescoAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default)
                => Task.FromResult(Resultados[aplicacao.Chave]);

            public Task<Result> AtualizarAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default) => Task.FromResult(Result.Sucesso());
        }

        private readonly InfraestruturaFixture _infra;
        private readonly PainelFalso _painel = new();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public LimpezaPendentePainelHttpE8bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string e8b) => api.WithWebHostBuilder(b =>
        {
            foreach (var f in new[] { "A1", "E1a", "E1b", "E3", "E4", "E7", "E7b", "P1", "E8" })
                b.UseSetting($"Features:{f}", "true");
            b.UseSetting("Features:E8b", e8b);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IPainelDeFatias>();
                s.AddSingleton<IPainelDeFatias>(_painel);
            });
        });

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static FatiaLida Fatia(string codigo, string status = "feito", string? limpezaDe = null) => new(
            codigo, $"Título {codigo}", status, true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false, null, true, [], limpezaDe);

        private sealed record Cena(Guid App, string Negocio);

        // X1: FatiaExcluida há 10 dias, sem -L (pendente, vencida com prazo 7). B2: aguardando excluída há 5 dias, -L pendente (não vencida).
        // B3: aguardando excluída há 20 dias, -L feito (sai da pendência). B4: aguardando há 9 dias (vencida).
        private async Task<Cena> CenaAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            var negocio = $"sub-n-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            app.DefinirPrazoLimpeza(7).IsSuccess.Should().BeTrue();
            ctx.Add(PessoaEntity.Criar(negocio, "Pessoa", $"{negocio}@x.com", DateTime.UtcNow));
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, negocio, PapelAplicacao.AprovadorNegocio));

            var z1 = await ctx.Set<EntregaEntity>().SingleAsync(e => e.Id == c.Entrega.Id, Ct);
            ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaEm)).CurrentValue = DateTime.UtcNow;
            ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaPorSub)).CurrentValue = negocio;

            var x1 = FatiaExcluidaEntity.Excluir(app.Id, "X1", false, negocio, "Pessoa", "Saiu do escopo", DateTime.UtcNow.AddDays(-10).AddHours(-1)).Value;
            x1.RegistrarIssueDeLimpeza(55);
            ctx.Add(x1);
            foreach (var (codigo, dias) in new[] { ("B2", 5), ("B3", 20) })
            {
                var lib = LiberacaoDaFatiaEntity.Criar(app.Id, c.Entrega.Id, codigo, semFlag: false, DateTime.UtcNow.AddDays(-40));
                lib.Excluir(negocio, "Pessoa", "Saiu do escopo", DateTime.UtcNow.AddDays(-dias).AddHours(-1)).IsSuccess.Should().BeTrue();
                ctx.Add(lib);
            }

            ctx.Add(LiberacaoDaFatiaEntity.Criar(app.Id, c.Entrega.Id, "B4", semFlag: false, DateTime.UtcNow.AddDays(-9).AddHours(-1)));
            await ctx.SaveChangesAsync(Ct);

            _painel.Resultados[app.PublicId.ToString()] = new ResultadoDoPainel(
                app.PublicId.ToString(), SituacaoDoPainel.Ok,
                [Fatia("X1"), Fatia("B2"), Fatia("B2-L", "em-execucao", "B2"), Fatia("B3"), Fatia("B3-L", "feito", "B3"), Fatia("B4")],
                DateTimeOffset.UtcNow, false, null);
            return new Cena(app.PublicId, negocio);
        }

        private async Task<JsonElement> ItensAsync(WebApplicationFactory<Program> api, Cena c)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", c.Negocio, []);
            var id = Guid.NewGuid().ToString("N");
            await api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, c.Negocio, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            var cliente = api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/fatias?aplicacoes={c.App}&aba=todas&tamanhoPagina=100");
            pedido.Headers.Add("Cookie", $"esteira_session={id}");
            var r = await cliente.SendAsync(pedido, Ct);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            return doc.RootElement.GetProperty("itens").Clone();
        }

        private static JsonElement Item(JsonElement itens, string codigo) => itens.EnumerateArray().Single(i => i.GetProperty("codigo").GetString() == codigo);

        [Fact, DisplayName("1-3: exclusões das duas tabelas saem com exclusao.limpezaPendente, idade, prazo e vencida; -L feito sai da pendência; aguardando vencida")]
        public async Task Painel_com_as_duas_origens()
        {
            var c = await CenaAsync();

            var itens = await ItensAsync(_ligada, c);

            var x1 = Item(itens, "X1");
            x1.GetProperty("estado").GetString().Should().Be("excluida");
            var ex1 = x1.GetProperty("exclusao");
            (ex1.GetProperty("limpezaPendente").GetBoolean(), ex1.GetProperty("idadeDias").GetInt32(), ex1.GetProperty("prazoDias").GetInt32(), ex1.GetProperty("vencida").GetBoolean())
                .Should().Be((true, 10, 7, true));

            var b2 = Item(itens, "B2");
            b2.GetProperty("estado").GetString().Should().Be("excluida");
            var ex2 = b2.GetProperty("exclusao");
            (ex2.GetProperty("limpezaPendente").GetBoolean(), ex2.GetProperty("idadeDias").GetInt32(), ex2.GetProperty("vencida").GetBoolean(), ex2.GetProperty("podePedirLimpeza").GetBoolean())
                .Should().Be((true, 5, false, true));

            var b3 = Item(itens, "B3");
            b3.GetProperty("estado").GetString().Should().Be("excluida");
            b3.GetProperty("exclusao").GetProperty("limpezaPendente").GetBoolean().Should().BeFalse();

            var b4 = Item(itens, "B4");
            b4.GetProperty("estado").GetString().Should().Be("aguardando-liberacao");
            (b4.GetProperty("liberacao").GetProperty("vencida").GetBoolean(), b4.GetProperty("liberacao").GetProperty("prazoDias").GetInt32()).Should().Be((true, 7));
        }

        [Fact, DisplayName("11: Features:E8b desligada: sem limpezaPendente, vencida nem prazoDias; aguardando excluída segue como na E7b")]
        public async Task Painel_desligada()
        {
            var c = await CenaAsync();

            var itens = await ItensAsync(_desligada, c);

            var ex1 = Item(itens, "X1").GetProperty("exclusao");
            ex1.TryGetProperty("limpezaPendente", out _).Should().BeFalse();
            ex1.TryGetProperty("vencida", out _).Should().BeFalse();
            ex1.TryGetProperty("prazoDias", out _).Should().BeFalse();
            Item(itens, "B4").GetProperty("liberacao").TryGetProperty("vencida", out _).Should().BeFalse();
            var b2 = Item(itens, "B2");
            (!b2.TryGetProperty("exclusao", out var ex) || ex.ValueKind == JsonValueKind.Null).Should().BeTrue();
            b2.GetProperty("liberacao").GetProperty("estado").GetString().Should().Be("excluida");
        }
    }
}
