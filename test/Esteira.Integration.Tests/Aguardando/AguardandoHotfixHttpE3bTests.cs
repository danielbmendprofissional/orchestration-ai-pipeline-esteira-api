using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Entregas;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Aguardando
{
    // E3b.3, critérios 6 e 10: "Hotfix pronto para abrir a Entrega" na caixa, com PostgreSQL real e IGitLab falso (a mesma leitura da E3c).
    [Trait("Fatia", "E3b")]
    public sealed class AguardandoHotfixHttpE3bTests(ApiDeTeste api, InfraestruturaFixture infra) : IClassFixture<ApiDeTeste>
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static readonly string[] Flags = ["P1", "E1a", "E1b", "E1c", "A1", "E3", "E3c", "E3b"];

        private WebApplicationFactory<Program> Com(bool gitlabFalha, params long[] issuesProntas) => api.WithWebHostBuilder(b =>
        {
            foreach (var f in Flags)
                b.UseSetting($"Features:{f}", "true");
            b.UseSetting("GitLab:Url", "https://gitlab.exemplo.com");
            b.ConfigureTestServices(s =>
            {
                var gitlab = Substitute.For<IGitLab>();
                gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ => gitlabFalha
                    ? Result<IReadOnlyList<IssueGitLabDto>>.Falha(new Erro("gitlab.indisponivel", "fora", TipoErro.Failure))
                    : Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([.. issuesProntas.Select(i => new IssueGitLabDto(i, "Hotfix: x", "opened", ["ready-for-human"]))]));
                gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso(
                    [.. issuesProntas.Select(i => new MergeRequestGitLabDto(i, "Corrige", "merged", "hotfix/x", $"#{i}", "success"))]));
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);
            });
        });

        private sealed record Cena(CenarioDeEntrega C, string Membro, string Analista, string Pediu);

        private async Task<Cena> CenaAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            string Sub(string p) => $"sub-{p}-{Guid.NewGuid():N}";
            var (membro, analista) = (Sub("m"), Sub("a"));
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, membro, PapelAplicacao.Membro));
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, analista, PapelAplicacao.Analista));
            ctx.Add(PapelAplicacaoEntity.Criar(app.Id, c.Pessoa.Sub, PapelAplicacao.Membro));
            await ctx.SaveChangesAsync(Ct);
            return new Cena(c, membro, analista, c.Pessoa.Sub);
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

        private async Task<List<JsonNode>> ItensAsync(WebApplicationFactory<Program> host, string sub)
        {
            var r = await EnviarAsync(host, HttpMethod.Get, "/api/v1/aguardando", await SessaoAsync(host, sub, []), tamanho: 100);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return [.. (await JsonAsync(r)).AsArray().Select(i => i!)];
        }

        private static string[] Ids(IEnumerable<JsonNode> itens) => [.. itens.Select(i => i["id"]!.GetValue<string>())];

        [Fact, DisplayName("Critério 6: hotfix pronto-para-entrega sem Entrega aparece a quem pode abrir Entrega; some do Analista e de quem pediu")]
        public async Task HotfixProntoParaQuemPodeAbrirEntrega()
        {
            var cena = await CenaAsync();
            await PedidoAsync(cena, 41);
            using var host = Com(false, 41);
            var id = $"hotfix-pronto:{cena.C.Aplicacao.PublicId}:41";

            var item = (await ItensAsync(host, cena.Membro)).Single(i => i["id"]!.GetValue<string>() == id);
            item["secao"]!.GetValue<string>().Should().Be("decisoes");
            item["titulo"]!.GetValue<string>().Should().Be("Hotfix pronto para abrir a Entrega");
            item["link"]!.GetValue<string>().Should().Be($"/aguardando#item={id}");
            item["acoes"]!.AsArray().Select(a => a!.GetValue<string>()).Should().Equal("abrir-entrega");

            Ids(await ItensAsync(host, cena.Analista)).Should().NotContain(id);
            Ids(await ItensAsync(host, cena.Pediu)).Should().NotContain(id, because: "quem pediu o hotfix não vê a própria Decisão");
            (await ItensAsync(host, Sub("mor"))).Should().NotContain(i => i["id"]!.GetValue<string>() == id);
        }

        [Fact, DisplayName("Critério 6: o pedido que já tem Entrega aberta não aparece mais (lido do banco, não do cache)")]
        public async Task HotfixComEntregaAbertaSome()
        {
            var cena = await CenaAsync();
            var pedido = await PedidoAsync(cena, 41);
            using var host = Com(false, 41);
            var id = $"hotfix-pronto:{cena.C.Aplicacao.PublicId}:41";
            Ids(await ItensAsync(host, cena.Membro)).Should().Contain(id);

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var entrega = EntregaEntity.AbrirHotfix(cena.C.Aplicacao, cena.C.Pessoa, cena.C.Projetos[0], true, pedido, T0).Value;
                await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            Ids(await ItensAsync(host, cena.Membro)).Should().NotContain(id);
        }

        [Fact, DisplayName("Critério 10: GitLab fora tira o item de hotfix, sem erro, e o resto da caixa vem")]
        public async Task GitLabForaNaoDerrubaACaixa()
        {
            var cena = await CenaAsync();
            await PedidoAsync(cena, 41);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                // um item de outro tipo para a mesma pessoa: o qa aguardando que o Aprovador técnico decide
                ctx.Add(PapelAplicacaoEntity.Criar(cena.C.Aplicacao.Id, cena.Membro, PapelAplicacao.AprovadorTecnico));
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(cena.C.Fluxo().PublicId, Ct))!;
                fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(5000, T0).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("success", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
            using var host = Com(true, 41);

            var ids = Ids(await ItensAsync(host, cena.Membro));

            ids.Should().NotContain($"hotfix-pronto:{cena.C.Aplicacao.PublicId}:41");
            ids.Should().Contain($"aprovar-etapa:{cena.C.Entrega.PublicId}:qa");
        }

        private static string Sub(string p) => $"sub-{p}-{Guid.NewGuid():N}";
    }
}
