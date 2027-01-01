using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E3.4 (critérios 16 e 17): leitura da Entrega com os dados da decisão e as permissões do Fluxo; PostgreSQL real, sessão simulada.
    [Trait("Fatia", "E3")]
    public sealed class EntregaPermissoesHttpTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public EntregaPermissoesHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = api.WithWebHostBuilder(b => { b.UseSetting("Features:E1b", "true"); b.UseSetting("Features:E3", "true"); });
            _desligada = api.WithWebHostBuilder(b => { b.UseSetting("Features:E1b", "true"); b.UseSetting("Features:E3", ""); });
        }

        // Entrega aberta por outra pessoa, Aprovador técnico com Pessoa registrada e o qa em aguardando-aprovacao.
        private async Task<(Cenario C, string Aprovador)> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PessoaEntity.Criar(c.Aprovador, "Aprovadora", $"{c.Aprovador}@x.com", Agora));
            await ctx.SaveChangesAsync(Ct);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(5000, Agora.AddMinutes(-5));
            qa.AplicarStatusDaPipeline("success", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            return (c, c.Aprovador);
        }

        private static string Entrega(Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}";

        private static string Rota(Cenario c, string acao) => $"{Entrega(c)}/fluxos/{c.Pipeline.Fluxo.PublicId}/etapas/qa/{acao}";

        private static JsonNode Etapa(JsonNode corpo, string nome)
            => corpo["fluxos"]![0]!["etapas"]!.AsArray().Single(e => e!["etapa"]!.GetValue<string>() == nome)!;

        [Fact, DisplayName("16: Aprovador técnico lê a Entrega com qa aguardando: permissões de aprovar e reprovar, sem decisão")]
        public async Task LeituraAntesDaDecisao()
        {
            var (c, aprovador) = await CenaAsync();

            var r = await EnviarAsync(_ligada, HttpMethod.Get, Entrega(c), await SessaoAsync(_ligada, aprovador));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var corpo = await JsonAsync(r);
            var p = corpo["fluxos"]![0]!["permissoes"]!;
            (p["podeAprovar"]!.GetValue<bool>(), p["podeReprovar"]!.GetValue<bool>(), p["podeConfirmarProducao"]!.GetValue<bool>(),
                p["podeUsarAtalho"]!.GetValue<bool>(), p["seraAutoaprovacao"]!.GetValue<bool>()).Should().Be((true, true, false, false, false));
            var qa = Etapa(corpo, "qa");
            qa["decididaPor"].Should().BeNull();
            qa["decididaEm"].Should().BeNull();
            qa["motivoDaDecisao"].Should().BeNull();
            qa["confirmadaEm"].Should().BeNull();
            qa["autoaprovacao"]!.GetValue<bool>().Should().BeFalse();
        }

        [Fact, DisplayName("16: depois de aprovar, a leitura traz quem decidiu e quando, e o Publicador vê que pode confirmar")]
        public async Task LeituraDepoisDeAprovar()
        {
            var (c, aprovador) = await CenaAsync();
            (await EnviarAsync(_ligada, HttpMethod.Post, Rota(c, "aprovar"), await SessaoAsync(_ligada, aprovador), new { motivo = "tudo certo no qa, segue" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var corpo = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Entrega(c), await SessaoAsync(_ligada, aprovador)));

            var qa = Etapa(corpo, "qa");
            (qa["estado"]!.GetValue<string>(), qa["decididaPor"]!.GetValue<string>(), qa["motivoDaDecisao"]!.GetValue<string>(), qa["autoaprovacao"]!.GetValue<bool>())
                .Should().Be(("concluido", "Aprovadora", "tudo certo no qa, segue", false));
            qa["decididaEm"].Should().NotBeNull();
            corpo["fluxos"]![0]!["permissoes"]!["podeAprovar"]!.GetValue<bool>().Should().BeFalse();
        }

        [Fact, DisplayName("16: depois de reprovar, a leitura traz estado reprovada com o motivo e sem permissões de aprovar")]
        public async Task LeituraDepoisDeReprovar()
        {
            var (c, aprovador) = await CenaAsync();
            (await EnviarAsync(_ligada, HttpMethod.Post, Rota(c, "reprovar"), await SessaoAsync(_ligada, aprovador), new { motivo = "falhou o teste de regressão" }))
                .StatusCode.Should().Be(HttpStatusCode.OK);

            var corpo = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Entrega(c), await SessaoAsync(_ligada, aprovador)));

            var qa = Etapa(corpo, "qa");
            (qa["estado"]!.GetValue<string>(), qa["motivoDaDecisao"]!.GetValue<string>()).Should().Be(("reprovada", "falhou o teste de regressão"));
            var p = corpo["fluxos"]![0]!["permissoes"]!;
            (p["podeAprovar"]!.GetValue<bool>(), p["podeReprovar"]!.GetValue<bool>()).Should().Be((false, false));
        }

        [Fact, DisplayName("17: Features:E3 desligada: rotas novas 404 e a leitura segue 200, com permissões false e Etapa inalterada")]
        public async Task FlagDesligada()
        {
            var (c, aprovador) = await CenaAsync();
            var sessao = await SessaoAsync(_desligada, aprovador);

            (await EnviarAsync(_desligada, HttpMethod.Post, Rota(c, "aprovar"), sessao, new { })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var r = await EnviarAsync(_desligada, HttpMethod.Get, Entrega(c), sessao);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var corpo = await JsonAsync(r);
            var p = corpo["fluxos"]![0]!["permissoes"]!.AsObject();
            p.Select(x => x.Value!.GetValue<bool>()).Should().OnlyContain(v => !v);
            Etapa(corpo, "qa")["estado"]!.GetValue<string>().Should().Be("aguardando-aprovacao");
        }

        [Fact, DisplayName("16: o OpenAPI descreve a decisão da Etapa e as permissões do Fluxo")]
        public async Task OpenApi()
        {
            var doc = JsonNode.Parse(await _ligada.CreateClient().GetStringAsync("/openapi/v1.json", Ct))!;

            var schemas = doc["components"]!["schemas"]!.AsObject();
            schemas["EtapaDto"]!["properties"]!.AsObject().Select(p => p.Key).Should().Contain(
                ["decididaPor", "decididaEm", "motivoDaDecisao", "autoaprovacao", "confirmadaEm"]);
            schemas["FluxoDaEntregaDto"]!["properties"]!.AsObject().Select(p => p.Key).Should().Contain("permissoes");
            schemas["PermissoesDoFluxoDto"]!["properties"]!.AsObject().Select(p => p.Key)
                .Should().BeEquivalentTo(["podeAprovar", "podeReprovar", "podeConfirmarProducao", "podeUsarAtalho", "seraAutoaprovacao", "podeSubstituir", "podeReexecutar", "podeAlterarTipo", "podeReaplicarRotulo", "podeLiberar", "podeDesligar", "podeReaplicar", "podeExcluir", "podeCancelar", "podeReverter", "podeVoltarEntrega", "podeDesvincular", "podeCancelarEntrega", "podeReexecutarLiberacao", "podeLiberarDepois", "motivoDeNaoPoder"]);
        }
    }
}
