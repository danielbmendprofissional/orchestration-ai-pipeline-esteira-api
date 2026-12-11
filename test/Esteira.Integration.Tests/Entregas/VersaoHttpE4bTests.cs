using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E4b.7 (critério 16 ponta a ponta e contrato OpenAPI final): PostgreSQL real, sessão simulada. Desligado (E4b ou E4), a Esteira é a da E4.
    [Trait("Fatia", "E4b")]
    public sealed class VersaoHttpE4bTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _semE4b;
        private readonly WebApplicationFactory<Program> _semE4;

        public VersaoHttpE4bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = api.WithWebHostBuilder(b => Config(b, "true", "true"));
            _semE4b = api.WithWebHostBuilder(b => Config(b, "true", ""));
            _semE4 = api.WithWebHostBuilder(b => Config(b, "", "true"));
        }

        private static void Config(Microsoft.AspNetCore.Hosting.IWebHostBuilder b, string e4, string e4b)
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", e4);
            b.UseSetting("Features:E4b", e4b);
        }

        private static string Entrega(Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}";
        private static string Fluxo(Cenario c) => $"{Entrega(c)}/fluxos/{c.Pipeline.Fluxo.PublicId}";

        // Fluxo com qa e hml aprovados e a prd aguardando a confirmação do Publicador.
        private async Task<Cenario> ProntoParaConfirmarAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PessoaEntity.Criar(c.Publicador, "Publicadora", $"{c.Publicador}@x.com", Agora));
            await ctx.SaveChangesAsync(Ct);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha);
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", Agora.AddMinutes(-30));
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", Agora.AddMinutes(-30));
            fluxo.AplicarAprovacao(Agora.AddMinutes(-30));
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task<(string? Versao, int Rotular)> GravadoAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = await ctx.Set<FluxoEntity>().AsNoTracking().SingleAsync(f => f.Id == c.Pipeline.Fluxo.Id, Ct);
            var rotular = await ctx.Set<AcaoBotEntity>().CountAsync(a => a.FluxoId == fluxo.Id && a.Tipo == TipoAcaoBot.Rotular, Ct);
            return (fluxo.Versao, rotular);
        }

        [Fact, DisplayName("16: com E4b ligada, Confirmar a produção grava 1.0.0 e a leitura traz versao; sem Ação rotular antes da prd concluir")]
        public async Task LigadaGravaNumero()
        {
            var c = await ProntoParaConfirmarAsync();
            var sessao = await SessaoAsync(_ligada, c.Publicador);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, $"{Fluxo(c)}/etapas/prd/confirmar", sessao);

            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync(Ct));
            (await GravadoAsync(c)).Should().Be(("1.0.0", 0));
            var f = (await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Entrega(c), sessao)))["fluxos"]![0]!;
            f["versao"]!["numero"]!.GetValue<string>().Should().Be("1.0.0");
            f["versao"]!["rotulo"]!["estado"]!.GetValue<string>().Should().Be("pendente");
        }

        [Fact, DisplayName("16: com E4b desligada, Confirmar não grava número nem Ação rotular e a leitura não traz versao nem as permissões novas")]
        public async Task DesligadaComoNaE4()
        {
            var c = await ProntoParaConfirmarAsync();
            var sessao = await SessaoAsync(_semE4b, c.Publicador);

            var r = await EnviarAsync(_semE4b, HttpMethod.Post, $"{Fluxo(c)}/etapas/prd/confirmar", sessao);

            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync(Ct));
            (await GravadoAsync(c)).Should().Be(((string?)null, 0));
            var f = (await JsonAsync(await EnviarAsync(_semE4b, HttpMethod.Get, Entrega(c), sessao)))["fluxos"]![0]!;
            f["versao"].Should().BeNull();
            f["permissoes"]!["podeAlterarTipo"].Should().BeNull();
            f["permissoes"]!["podeReaplicarRotulo"].Should().BeNull();
            (await EnviarAsync(_semE4b, HttpMethod.Put, $"{Fluxo(c)}/tipo-da-mudanca", sessao, new { tipo = "major" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EnviarAsync(_semE4b, HttpMethod.Post, $"{Fluxo(c)}/rotulo/reaplicar", sessao)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("16: com E4 desligada o E4b não vale sozinho: rotas novas 404 e leitura sem versao")]
        public async Task SemE4OE4bNaoVale()
        {
            var c = await ProntoParaConfirmarAsync();
            var sessao = await SessaoAsync(_semE4, c.Publicador);

            (await EnviarAsync(_semE4, HttpMethod.Put, $"{Fluxo(c)}/tipo-da-mudanca", sessao, new { tipo = "major" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EnviarAsync(_semE4, HttpMethod.Post, $"{Fluxo(c)}/rotulo/reaplicar", sessao)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var f = (await JsonAsync(await EnviarAsync(_semE4, HttpMethod.Get, Entrega(c), sessao)))["fluxos"]![0]!;
            f["versao"].Should().BeNull();
            f["permissoes"]!["podeAlterarTipo"].Should().BeNull();
            (await GravadoAsync(c)).Should().Be(((string?)null, 0));
        }

        [Fact, DisplayName("7/15: o OpenAPI descreve as duas rotas novas (204/400/401/403/404/409), VersaoDoFluxoDto, RotuloDaVersaoDto e as duas permissões")]
        public async Task ContratoOpenApi()
        {
            var doc = JsonNode.Parse(await _ligada.CreateClient().GetStringAsync("/openapi/v1.json", Ct))!;
            var paths = doc["paths"]!.AsObject();
            var schemas = doc["components"]!["schemas"]!.AsObject();

            var put = paths["/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/tipo-da-mudanca"]!["put"]!;
            put["responses"]!.AsObject().Select(r => r.Key).Should().BeEquivalentTo(["204", "400", "401", "403", "404", "409"]);
            put["requestBody"]!["content"]!.AsObject().ContainsKey("application/json").Should().BeTrue();
            schemas["TipoDaMudancaRequest"]!["properties"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(["tipo"]);

            var post = paths["/api/v1/entregas/{entregaId}/fluxos/{fluxoId}/rotulo/reaplicar"]!["post"]!;
            post["responses"]!.AsObject().Select(r => r.Key).Should().BeEquivalentTo(["204", "401", "403", "404", "409"]);
            post["requestBody"].Should().BeNull("o Reaplicar não recebe corpo");
            foreach (var resposta in new[] { put, post }.SelectMany(o => new[] { "403", "404", "409" }.Select(s => o["responses"]![s]!)))
                resposta["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/RespostaDeErro");

            schemas["VersaoDoFluxoDto"]!["properties"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(["numero", "prevista", "previstaProvisoria", "rotulo"]);
            schemas["RotuloDaVersaoDto"]!["properties"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo(["estado", "aplicadoEm"]);
            schemas["FluxoDaEntregaDto"]!["properties"]!.AsObject().Select(p => p.Key).Should().Contain("versao");
            schemas["PermissoesDoFluxoDto"]!["properties"]!.AsObject().Select(p => p.Key).Should().Contain(["podeAlterarTipo", "podeReaplicarRotulo"]);
        }
    }
}
