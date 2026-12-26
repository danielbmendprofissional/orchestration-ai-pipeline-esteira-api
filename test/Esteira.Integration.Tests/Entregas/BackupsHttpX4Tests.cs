using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // X4.2 (spec 19, critérios 5 a 7): GET /api/v1/entregas/{entregaId}/backups com PostgreSQL real e sessão simulada.
    [Trait("Fatia", "X4")]
    public sealed class BackupsHttpX4Tests : IClassFixture<ApiDeTeste>
    {
        private static readonly DateTime Base = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

        private readonly InfraestruturaFixture _infra;
        private readonly ApiDeTeste _api;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public BackupsHttpX4Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api;
            _ligada = Com("true");
            _desligada = Com("");
        }

        private WebApplicationFactory<Program> Com(string x4) => _api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:X4", x4);
        });

        private static string Url(Guid entrega) => $"/api/v1/entregas/{entrega}/backups";

        private async Task SemearAsync(long fluxoId, string nome, DateTime feitoEm, string? versao = null)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(BackupPrePublicacaoEntity.Criar(fluxoId, nome, "/backups/" + nome, feitoEm).Value);
            await ctx.SaveChangesAsync(Ct);
            if (versao is not null)
                await ctx.Database.ExecuteSqlAsync($"UPDATE esteira.\"Fluxo\" SET \"Versao\" = {versao} WHERE \"Id\" = {fluxoId}", Ct);
        }

        private Task<ExcecoesHttp.Cenario> CenaAsync() => new ExcecoesHttp(_infra).CriarAsync();

        private async Task<HttpResponseMessage> LerAsync(Guid entrega, string sub, params string[] perfis)
            => await EnviarAsync(_ligada, HttpMethod.Get, Url(entrega), await SessaoAsync(_ligada, sub, perfis));

        [Fact, DisplayName("5: os 3 mais recentes da Aplicação da Entrega, do mais novo ao mais antigo, com Projeto e versão do Fluxo, sem local")]
        public async Task TresMaisRecentes()
        {
            var c = await CenaAsync();
            var primeira = c.Pipeline.Entrega.PublicId;
            // Gravados fora de ordem, em Fluxos diferentes da mesma Aplicação.
            await SemearAsync(c.Pipeline.Fluxo.Id, "d2.dump", Base.AddDays(2), "1.2.0");
            await SemearAsync((await c.Pipeline.OutroFluxoAsync(_infra)).Id, "d4.dump", Base.AddDays(4), "1.4.0");
            await SemearAsync((await c.Pipeline.OutroFluxoAsync(_infra)).Id, "d1.dump", Base.AddDays(1), "1.1.0");
            await SemearAsync((await c.Pipeline.OutroFluxoAsync(_infra)).Id, "d3.dump", Base.AddDays(3));
            var outra = await CenaAsync();
            await SemearAsync(outra.Pipeline.Fluxo.Id, "de-outra-aplicacao.dump", Base.AddDays(9), "9.0.0");

            var r = await LerAsync(primeira, c.Membro);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var texto = await r.Content.ReadAsStringAsync(Ct);
            var itens = JsonNode.Parse(texto)!.AsArray();
            itens.Select(i => i!["nome"]!.GetValue<string>()).Should().Equal("d4.dump", "d3.dump", "d2.dump");
            itens.Select(i => i!["projeto"]!.GetValue<string>()).Should().AllBe(c.Pipeline.Projeto.Nome);
            itens.Select(i => i!["versao"]?.GetValue<string>()).Should().Equal("1.4.0", null, "1.2.0");
            itens[1]!.AsObject().ContainsKey("versao").Should().BeTrue("o contrato é `versao: string|null`");
            itens[0]!["feitoEm"]!.GetValue<string>().Should().Be("2026-12-24T10:00:00Z");
            itens[0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("nome", "projeto", "versao", "feitoEm");
            texto.Should().NotContain("/backups/");
        }

        [Fact, DisplayName("5: Aplicação sem backup devolve lista vazia")]
        public async Task Vazio()
        {
            var c = await CenaAsync();

            var r = await LerAsync(c.Pipeline.Entrega.PublicId, c.Membro);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(r)).AsArray().Should().BeEmpty();
        }

        [Fact, DisplayName("6: qualquer papel na Aplicação e o MOR leem; sem sessão é 401")]
        public async Task QuemLe()
        {
            var c = await CenaAsync();
            var entrega = c.Pipeline.Entrega.PublicId;

            foreach (var sub in new[] { c.Membro, c.Aprovador, c.Publicador })
                (await LerAsync(entrega, sub)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await LerAsync(entrega, $"sub-mor-{Guid.NewGuid():N}", "mor")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await EnviarAsync(_ligada, HttpMethod.Get, Url(entrega), null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact, DisplayName("6: Entrega inexistente e sem acesso respondem o mesmo 404 entrega.nao-encontrada")]
        public async Task SemAcesso()
        {
            var c = await CenaAsync();
            await SemearAsync(c.Pipeline.Fluxo.Id, "a.dump", Base);

            var semPapel = await LerAsync(c.Pipeline.Entrega.PublicId, c.Outro);
            var inexistente = await LerAsync(Guid.NewGuid(), c.Membro);

            foreach (var r in new[] { semPapel, inexistente })
            {
                r.StatusCode.Should().Be(HttpStatusCode.NotFound);
                (await CodigoAsync(r)).Should().Be("entrega.nao-encontrada");
            }
        }

        [Fact, DisplayName("7: com Features:X4 desligada a leitura responde 404")]
        public async Task FlagDesligada()
        {
            var c = await CenaAsync();
            await SemearAsync(c.Pipeline.Fluxo.Id, "a.dump", Base);

            var r = await EnviarAsync(_desligada, HttpMethod.Get, Url(c.Pipeline.Entrega.PublicId), await SessaoAsync(_desligada, c.Membro));

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().NotContain("a.dump");
        }

        [Fact, DisplayName("OpenAPI v1: a leitura devolve BackupDaEntregaDto[] (nome, projeto, versao, feitoEm) e 404 RespostaDeErro")]
        public async Task OpenApi()
        {
            var doc = JsonNode.Parse(await _api.CreateClient().GetStringAsync("/openapi/v1.json", Ct))!;
            var respostas = doc["paths"]!["/api/v1/entregas/{entregaId}/backups"]!["get"]!["responses"]!;

            respostas["200"]!["content"]!["application/json"]!["schema"]!["items"]!["$ref"]!.GetValue<string>()
                .Should().Be("#/components/schemas/BackupDaEntregaDto");
            respostas["404"]!["content"]!["application/json"]!["schema"]!["$ref"]!.GetValue<string>().Should().Be("#/components/schemas/RespostaDeErro");
            var dto = doc["components"]!["schemas"]!["BackupDaEntregaDto"]!;
            dto["properties"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("nome", "projeto", "versao", "feitoEm");
            dto["required"]!.AsArray().Select(x => x!.GetValue<string>()).Should().Contain("versao");
        }
    }
}
