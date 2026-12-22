using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Aguardando
{
    // E3b.3, critérios 8 e 9 e a contagem: Para corrigir, Para acompanhar e GET /aguardando/contagem, com PostgreSQL real e sessão simulada.
    [Trait("Fatia", "E3b")]
    public sealed class AguardandoSecoesHttpE3bTests : IClassFixture<ApiDeTeste>
    {
        private const string Rota = "/api/v1/aguardando";

        private readonly InfraestruturaFixture _infra;
        private readonly ApiDeTeste _api;
        private readonly WebApplicationFactory<Program> _ligada;

        public AguardandoSecoesHttpE3bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _api = api;
            _infra = infra;
            _ligada = Com(("E3b", "true"), ("E3", "true"), ("E3c", "true"), ("P1", "true"), ("E4", "true"), ("E7", "true"));
        }

        private WebApplicationFactory<Program> Com(params (string Flag, string Valor)[] flags)
            => _api.WithWebHostBuilder(b => { foreach (var (f, v) in flags) b.UseSetting($"Features:{f}", v); });

        private static string Sub(string p) => $"sub-{p}-{Guid.NewGuid():N}";

        private async Task<List<JsonNode>> ItensAsync(string sub, bool mor = false)
        {
            var r = await EnviarAsync(_ligada, HttpMethod.Get, Rota, await SessaoAsync(_ligada, sub, mor ? ["mor"] : []), tamanho: 100);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return [.. (await JsonAsync(r)).AsArray().Select(i => i!)];
        }

        private static string[] Ids(IEnumerable<JsonNode> itens) => [.. itens.Select(i => i["id"]!.GetValue<string>())];

        private static JsonNode Item(IEnumerable<JsonNode> itens, string id) => itens.Single(i => i["id"]!.GetValue<string>() == id);

        private async Task DarPapelAsync(long aplicacaoId, string sub, PapelAplicacao papel)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(aplicacaoId, sub, papel));
            await ctx.SaveChangesAsync(Ct);
        }

        // Gate bloqueou a qa (quem abriu a Entrega é a Pessoa do cenário).
        private async Task GateBloqueouAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(5000, Agora.AddHours(-2)).IsSuccess.Should().BeTrue();
            qa.Bloquear("gate.bloqueado", Agora.AddHours(-1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
        }

        private async Task QaReprovadaAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(5000, Agora.AddHours(-3)).IsSuccess.Should().BeTrue();
            qa.AplicarStatusDaPipeline("success", Agora.AddHours(-2)).IsSuccess.Should().BeTrue();
            var quem = PessoaEntity.Criar(Sub("rep"), "Revisora", "r@x.com", Agora);
            ctx.Add(quem);
            await ctx.SaveChangesAsync(Ct);
            qa.Reprovar(quem, "contraste do botão no tema escuro", Agora.AddHours(-1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
        }

        [Fact, DisplayName("Critério 8: gate que bloqueou a Entrega que a pessoa abriu vai para Para corrigir, só a ela")]
        public async Task GateBloqueouEntregaDaPessoa()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await GateBloqueouAsync(c);
            var quemAbriu = c.Pipeline.Pessoa.Sub;
            await DarPapelAsync(c.Id, quemAbriu, PapelAplicacao.Membro);
            var id = $"corrigir-gate:{c.Pipeline.Entrega.PublicId}:qa";

            var item = Item(await ItensAsync(quemAbriu), id);
            item["secao"]!.GetValue<string>().Should().Be("para-corrigir");
            item["tipo"]!.GetValue<string>().Should().Be("corrigir-gate");
            item["aplicacao"]!["id"]!.GetValue<Guid>().Should().Be(c.AplicacaoId);
            item["link"]!.GetValue<string>().Should().Be($"/aguardando#item={id}");

            Ids(await ItensAsync(c.Aprovador)).Should().NotContain(id);
            Ids(await ItensAsync(Sub("mor"), mor: true)).Should().NotContain(id, because: "Para corrigir é pessoal, nem o MOR vê o dos outros");
        }

        [Fact, DisplayName("Critério 8: Fatia reprovada que a pessoa abriu vai para Para corrigir")]
        public async Task FatiaReprovadaDaPessoa()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await QaReprovadaAsync(c);
            var quemAbriu = c.Pipeline.Pessoa.Sub;
            await DarPapelAsync(c.Id, quemAbriu, PapelAplicacao.Membro);
            var id = $"corrigir-reprovada:{c.Pipeline.Entrega.PublicId}:qa";

            (await ItensAsync(quemAbriu)).Should().Contain(i => i["id"]!.GetValue<string>() == id && i["secao"]!.GetValue<string>() == "para-corrigir");
            Ids(await ItensAsync(c.Aprovador)).Should().NotContain(id);
        }

        [Fact, DisplayName("Critério 9: Exceção que a pessoa pediu e vence em até 7 dias, ou já venceu, vai para Para acompanhar; a de prazo longo não")]
        public async Task ExcecaoVencendo()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var pediu = Sub("pediu");
            await DarPapelAsync(c.Id, pediu, PapelAplicacao.Membro);
            var http = new ExcecoesHttp(_infra);
            var vencendo = await http.SemearAsync(c, $"chave-{Guid.NewGuid():N}", EstadoExcecao.Ativa, diasDeValidade: 3, pedidaPor: pediu);
            var vencida = await http.SemearAsync(c, $"chave-{Guid.NewGuid():N}", EstadoExcecao.Ativa, diasDeValidade: -2, pedidaPor: pediu);
            var longa = await http.SemearAsync(c, $"chave-{Guid.NewGuid():N}", EstadoExcecao.Ativa, diasDeValidade: 20, pedidaPor: pediu);

            var itens = await ItensAsync(pediu);

            Item(itens, $"excecao-vencendo:{vencendo.PublicId}")["secao"]!.GetValue<string>().Should().Be("para-acompanhar");
            Ids(itens).Should().Contain($"excecao-vencendo:{vencida.PublicId}").And.NotContain($"excecao-vencendo:{longa.PublicId}");
            Ids(await ItensAsync(c.Aprovador)).Should().NotContain($"excecao-vencendo:{vencendo.PublicId}", because: "é a Exceção de quem pediu");
        }

        [Fact, DisplayName("Critério 9: pedido de Exceção da própria pessoa que espera o aprovador vai para Para acompanhar")]
        public async Task PedidoDeExcecaoEsperandoOutraPessoa()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var pediu = Sub("pediu");
            await DarPapelAsync(c.Id, pediu, PapelAplicacao.Membro);
            var pendente = await new ExcecoesHttp(_infra).SemearAsync(c, $"chave-{Guid.NewGuid():N}", pedidaPor: pediu);
            var id = $"excecao-pendente:{pendente.PublicId}";

            Item(await ItensAsync(pediu), id)["secao"]!.GetValue<string>().Should().Be("para-acompanhar");
            Item(await ItensAsync(c.Aprovador), $"aprovar-excecao:{pendente.PublicId}")["secao"]!.GetValue<string>().Should().Be("decisoes");
            Ids(await ItensAsync(c.Aprovador)).Should().NotContain(id);
        }

        [Fact, DisplayName("Critério 9: Fatia aguardando liberação além do prazo da Aplicação é lembrete em Para acompanhar; dentro do prazo, não")]
        public async Task LiberacaoAtrasada()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var negocio = Sub("neg");
            await DarPapelAsync(c.Id, negocio, PapelAplicacao.AprovadorNegocio);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.AddRange(
                    LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "ATRASADA", false, Agora.AddDays(-AplicacaoEntity.PrazoLimpezaPadraoDias - 1)),
                    LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "EMDIA", false, Agora.AddDays(-2)));
                await ctx.SaveChangesAsync(Ct);
            }

            var itens = await ItensAsync(negocio);

            var atrasada = itens.Single(i => i["tipo"]!.GetValue<string>() == "liberacao-atrasada");
            atrasada["secao"]!.GetValue<string>().Should().Be("para-acompanhar");
            atrasada["referencia"]!.GetValue<string>().Should().Be("ATRASADA");
            Ids(await ItensAsync(c.Aprovador)).Should().NotContain(atrasada["id"]!.GetValue<string>(), because: "o lembrete é de quem libera");
        }

        [Fact, DisplayName("Contagem: devolve total e decisoes da mesma caixa, sem paginar, e exige sessão")]
        public async Task Contagem()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var sub = Sub("cont");
            await DarPapelAsync(c.Id, sub, PapelAplicacao.AprovadorTecnico);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(5000, Agora.AddMinutes(-5)).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("success", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
            await new ExcecoesHttp(_infra).SemearAsync(c, $"chave-{Guid.NewGuid():N}", EstadoExcecao.Ativa, diasDeValidade: 3, pedidaPor: sub);

            var r = await EnviarAsync(_ligada, HttpMethod.Get, $"{Rota}/contagem", await SessaoAsync(_ligada, sub, []));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = (await JsonAsync(r)).AsObject();
            json.Select(p => p.Key).Should().BeEquivalentTo(["total", "decisoes"]);
            json["total"]!.GetValue<int>().Should().Be(2);
            json["decisoes"]!.GetValue<int>().Should().Be(1);
            (await EnviarAsync(_ligada, HttpMethod.Get, $"{Rota}/contagem", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact, DisplayName("Critério 19: sem Features:E3b, ou sem E3, E3c ou P1, a contagem responde 404 sem corpo")]
        public async Task ContagemComFlagDesligada()
        {
            (string, string)[] todas = [("E3b", "true"), ("E3", "true"), ("E3c", "true"), ("P1", "true")];
            foreach (var faltando in todas.Select(t => t.Item1))
            {
                var api = Com([.. todas.Select(t => t.Item1 == faltando ? (t.Item1, "false") : t)]);
                var r = await EnviarAsync(api, HttpMethod.Get, $"{Rota}/contagem", await SessaoAsync(api, Sub("f"), []));

                r.StatusCode.Should().Be(HttpStatusCode.NotFound, because: $"falta {faltando}");
                (await r.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
            }
        }
    }
}
