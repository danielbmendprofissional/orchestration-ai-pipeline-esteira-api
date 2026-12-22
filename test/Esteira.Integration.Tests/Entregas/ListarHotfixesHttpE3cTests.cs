using System.ComponentModel;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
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
    // E3c.3 (spec 16, critérios 3, 8, 28): GET /hotfixes por HTTP, com PostgreSQL real e IGitLab falso.
    [Trait("Fatia", "E3c")]
    public sealed class ListarHotfixesHttpE3cTests(ApiDeTeste api, InfraestruturaFixture infra) : IClassFixture<ApiDeTeste>
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static readonly string[] Flags = ["P1", "E1a", "E1c", "E3", "E3c"];
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private WebApplicationFactory<Program> Com(string? desligada, params long[] issuesMergeadas) => api.WithWebHostBuilder(b =>
        {
            foreach (var f in Flags.Append("A1").Append("E1b"))
                b.UseSetting($"Features:{f}", f == desligada ? string.Empty : "true");
            b.UseSetting("GitLab:Url", "https://gitlab.exemplo.com");
            b.ConfigureTestServices(s =>
            {
                var gitlab = Substitute.For<IGitLab>();
                gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(
                    [.. issuesMergeadas.Select(i => new IssueGitLabDto(i, "Hotfix: x", "opened", ["ready-for-human"]))]));
                gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso(
                    [.. issuesMergeadas.Select(i => new MergeRequestGitLabDto(i, "Corrige", "merged", "hotfix/x", $"#{i}", "success"))]));
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);
            });
        });

        private sealed record Cena(CenarioDeEntrega C, string Membro);

        private async Task<Cena> CenaAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var sub = $"sub-lh-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            ctx.Add(PessoaEntity.Criar(sub, "Pessoa", $"{sub}@x.com", DateTime.UtcNow));
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.Membro));
            await ctx.SaveChangesAsync(Ct);
            return new Cena(c, sub);
        }

        private async Task<PedidoDeHotfixEntity> PedidoAsync(Cena cena, long issue)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var pedido = PedidoDeHotfixEntity.Criar(
                cena.C.Aplicacao, cena.C.Projetos[0], issue, $"Motivo {issue}", ExecutorDoHotfix.Humano, cena.C.Pessoa, T0).Value;
            await new PedidoDeHotfixRepositorio(ctx).AdicionarAsync(pedido, Ct);
            await ctx.SaveChangesAsync(Ct);
            return pedido;
        }

        private async Task<Guid> EntregaAsync(Cena cena, PedidoDeHotfixEntity pedido, bool concluida)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var entrega = EntregaEntity.AbrirHotfix(cena.C.Aplicacao, cena.C.Pessoa, cena.C.Projetos[0], true, pedido, T0).Value;
            if (concluida)
            {
                var fluxo = entrega.Fluxos[0];
                fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", T0);
                fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", T0);
                fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(5, T0).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", T0.AddMinutes(5)).IsSuccess.Should().BeTrue();
                entrega.EncerrarSeConcluida([]).Should().BeTrue();
            }

            await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
            await ctx.SaveChangesAsync(Ct);
            return entrega.PublicId;
        }

        private static async Task<HttpResponseMessage> GetAsync(WebApplicationFactory<Program> host, string url, string sub)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", sub, []);
            var id = Guid.NewGuid().ToString("N");
            await host.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            var cliente = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Get, url);
            pedido.Headers.Add("Cookie", $"esteira_session={id}");
            return await cliente.SendAsync(pedido, Ct);
        }

        [Fact, DisplayName("8: lista os pedidos gravados com Projeto, quem pediu e entregaId; o de Entrega concluída sai")]
        public async Task Lista()
        {
            var cena = await CenaAsync();
            await PedidoAsync(cena, 41);
            var aberta = await EntregaAsync(cena, await PedidoAsync(cena, 42), concluida: false);
            await EntregaAsync(cena, await PedidoAsync(cena, 43), concluida: true);
            using var host = Com(null, 41, 42, 43);

            var r = await GetAsync(host, "/api/v1/hotfixes", cena.Membro);

            var texto = await r.Content.ReadAsStringAsync(Ct);
            r.StatusCode.Should().Be(HttpStatusCode.OK, texto);
            using var doc = JsonDocument.Parse(texto);
            doc.RootElement.GetProperty("avisos").GetArrayLength().Should().Be(0);
            var itens = doc.RootElement.GetProperty("itens").EnumerateArray().ToList();
            itens.Select(i => i.GetProperty("issue").GetInt64()).Should().Equal(42L, 41L);
            itens[0].GetProperty("entregaId").GetGuid().Should().Be(aberta);
            itens[0].GetProperty("permissoes").GetProperty("podeAbrirEntrega").GetBoolean().Should().BeFalse();
            var livre = itens[1];
            livre.GetProperty("entregaId").ValueKind.Should().Be(JsonValueKind.Null);
            livre.GetProperty("motivo").GetString().Should().Be("Motivo 41");
            livre.GetProperty("estado").GetString().Should().Be("pronto-para-entrega");
            livre.GetProperty("executor").GetString().Should().Be("humano");
            livre.GetProperty("pedidoPor").GetProperty("nome").GetString().Should().Be("Fulano");
            livre.GetProperty("projeto").GetProperty("id").GetGuid().Should().Be(cena.C.Projetos[0].PublicId);
            livre.GetProperty("aplicacao").GetProperty("id").GetGuid().Should().Be(cena.C.Aplicacao.PublicId);
            livre.GetProperty("mr").GetProperty("statusPipeline").GetString().Should().Be("success");
            livre.GetProperty("permissoes").GetProperty("podeAbrirEntrega").GetBoolean().Should().BeTrue();
        }

        [Fact, DisplayName("tipo na leitura e na lista de Entregas")]
        public async Task Tipo()
        {
            var cena = await CenaAsync();
            var hotfix = await EntregaAsync(cena, await PedidoAsync(cena, 41), concluida: false);
            using var host = Com(null);

            using var lista = JsonDocument.Parse(await (await GetAsync(host, "/api/v1/entregas", cena.Membro)).Content.ReadAsStringAsync(Ct));
            using var leitura = JsonDocument.Parse(await (await GetAsync(host, $"/api/v1/entregas/{hotfix}", cena.Membro)).Content.ReadAsStringAsync(Ct));

            lista.RootElement.EnumerateArray().ToDictionary(i => i.GetProperty("id").GetGuid(), i => i.GetProperty("tipo").GetString())
                .Should().BeEquivalentTo(new Dictionary<Guid, string> { [hotfix] = "hotfix", [cena.C.Entrega.PublicId] = "normal" });
            leitura.RootElement.GetProperty("tipo").GetString().Should().Be("hotfix");
        }

        [Fact, DisplayName("3: aplicacaoId sem papel responde 404 aplicacao.nao-encontrada; sem filtro, lista vazia")]
        public async Task SemPapel()
        {
            var cena = await CenaAsync();
            var estranho = $"sub-lh-{Guid.NewGuid():N}";
            using var host = Com(null, 41);

            var r = await GetAsync(host, $"/api/v1/hotfixes?aplicacaoId={cena.C.Aplicacao.PublicId}", estranho);
            var todas = await GetAsync(host, "/api/v1/hotfixes", estranho);

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("aplicacao.nao-encontrada");
            using var doc = JsonDocument.Parse(await todas.Content.ReadAsStringAsync(Ct));
            doc.RootElement.GetProperty("itens").GetArrayLength().Should().Be(0);
        }

        [Theory, DisplayName("28: com E3c ou qualquer dependência desligada GET /hotfixes responde 404")]
        [InlineData("E3c")]
        [InlineData("P1")]
        [InlineData("E1a")]
        [InlineData("E1c")]
        [InlineData("E3")]
        public async Task FlagDesligada(string flag)
        {
            var cena = await CenaAsync();
            using var host = Com(flag);

            var r = await GetAsync(host, "/api/v1/hotfixes", cena.Membro);

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
        }
    }
}
