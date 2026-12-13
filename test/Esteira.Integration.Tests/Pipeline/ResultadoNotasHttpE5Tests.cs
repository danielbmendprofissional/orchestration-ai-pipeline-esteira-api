using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Analises;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Esteira.Integration.Tests.Pipeline
{
    // E5.4: campo `notas` do `POST /api/pipeline/v2/resultado` fim a fim (id_token, handler real, PostgreSQL real, schema pelas migrations).
    [Trait("Fatia", "E5")]
    public sealed class ResultadoNotasHttpE5Tests(PipelineApiReal api, InfraestruturaFixture infra) : IClassFixture<PipelineApiReal>
    {
        private const string Segredo = "texto-de-terceiro-que-nao-vai-ao-log";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class CapturaDeLog : ILoggerProvider, ILogger
        {
            public List<string> Linhas { get; } = [];
            public ILogger CreateLogger(string categoryName) => this;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (Linhas)
                    Linhas.Add(formatter(state, exception) + exception);
            }
            public void Dispose() { }
        }

        private readonly CapturaDeLog _log = new();

        private HttpClient Cliente(bool e5 = true) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E5", e5 ? "true" : "false");
            b.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(_log));
        }).CreateClient();

        private static JsonObject NotasValidas(string caminho = "/api/x") => new()
        {
            ["endpoints"] = new JsonArray(new JsonObject { ["metodo"] = "GET", ["caminho"] = caminho, ["mudanca"] = "adicionado", ["resumo"] = Segredo }),
            ["rotas"] = new JsonArray(new JsonObject { ["caminho"] = "/entregas", ["mudanca"] = "alterado" }),
            ["screenshots"] = new JsonArray(new JsonObject { ["rota"] = "/entregas", ["url"] = "https://img.exemplo/a.png" })
        };

        private static JsonObject Corpo(CenarioDePipeline c, string process, string env, JsonObject? notas) => new()
        {
            ["process"] = process, ["env"] = env,
            ["entrega_id"] = c.Entrega.PublicId.ToString(), ["fluxo_id"] = c.Fluxo.PublicId.ToString(),
            ["sha"] = CenarioDePipeline.Sha, ["projeto"] = c.Caminho, ["pipeline_id"] = "701",
            ["analises"] = new JsonArray(new JsonObject
            {
                ["fonte"] = "smoke", ["tipo"] = "ferramenta", ["escopo"] = "deploy", ["destino"] = "k8s-a", ["veredito"] = "aprovado", ["achados"] = new JsonArray()
            }),
            ["notas"] = notas
        };

        private async Task<(HttpStatusCode Status, string Texto)> PostAsync(HttpClient cliente, CenarioDePipeline c, JsonObject corpo)
        {
            var pedido = new HttpRequestMessage(HttpMethod.Post, "/api/pipeline/v2/resultado")
            {
                Content = new StringContent(corpo.ToJsonString(), Encoding.UTF8, "application/json")
            };
            pedido.Headers.TryAddWithoutValidation("Authorization", "Bearer " + api.Emissor.IdToken(c.Caminho));
            var resposta = await cliente.SendAsync(pedido, Ct);
            return (resposta.StatusCode, await resposta.Content.ReadAsStringAsync(Ct));
        }

        private async Task<CenarioDePipeline> CenarioAbertoAsync()
        {
            var c = await CenarioDePipeline.CriarAsync(infra);
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var fluxo = await ctx.Set<FluxoEntity>().Include(f => f.Etapas).SingleAsync(f => f.Id == c.Fluxo.Id, Ct);
            fluxo.RegistrarSha(CenarioDePipeline.Sha);
            foreach (var e in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml, EtapaDoFluxo.Prd })
                fluxo.Etapa(e).IniciarExecucao(701, DateTime.UtcNow);
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task<InsumoDasNotasEntity?> InsumoAsync(CenarioDePipeline c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<InsumoDasNotasEntity>().AsNoTracking().SingleOrDefaultAsync(i => i.FluxoId == c.Fluxo.Id, Ct);
        }

        private async Task<int> AnalisesAsync(CenarioDePipeline c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<AnaliseEntity>().CountAsync(a => a.FluxoId == c.Fluxo.Id, Ct);
        }

        private async Task<EstadoEtapa> EstadoAsync(CenarioDePipeline c, EtapaDoFluxo etapa)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return (await ctx.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.FluxoId == c.Fluxo.Id && e.Etapa == etapa, Ct)).Estado;
        }

        [Theory, DisplayName("5: notas validas em qa/hml respondem 200, gravam o insumo e a leitura (NotasQuery) o devolve; a Etapa nao muda")]
        [InlineData("fluxo", "qa", EtapaDoFluxo.Qa)]
        [InlineData("promocao", "hml", EtapaDoFluxo.Hml)]
        public async Task ValidoGrava(string process, string env, EtapaDoFluxo etapa)
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(), c, Corpo(c, process, env, NotasValidas()));

            status.Should().Be(HttpStatusCode.OK, texto);
            JsonNode.Parse(texto)!["decisao"]!.GetValue<string>().Should().Be("liberado");
            var insumo = await InsumoAsync(c);
            insumo.Should().NotBeNull();
            insumo!.Endpoints.Single().Resumo.Should().Be(Segredo);
            insumo.Screenshots.Single().Url.Should().Be("https://img.exemplo/a.png");
            insumo.RecebidoEm.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));
            (await EstadoAsync(c, etapa)).Should().Be(EstadoEtapa.Executando);
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            (await new NotasQuery(leitura).ObterAsync(c.Fluxo.Id, Ct)).Insumo!.Endpoints.Should().ContainSingle();
        }

        [Fact, DisplayName("5: segundo resultado com notas substitui o insumo (ultima gravacao vence)")]
        public async Task Substitui()
        {
            var c = await CenarioAbertoAsync();
            var cliente = Cliente();

            (await PostAsync(cliente, c, Corpo(c, "fluxo", "qa", NotasValidas("/primeiro")))).Status.Should().Be(HttpStatusCode.OK);
            (await PostAsync(cliente, c, Corpo(c, "fluxo", "qa", NotasValidas("/segundo")))).Status.Should().Be(HttpStatusCode.OK);

            (await InsumoAsync(c))!.Endpoints.Single().Caminho.Should().Be("/segundo");
        }

        [Fact, DisplayName("7: resultado sem notas nao toca no insumo anterior e nao falha")]
        public async Task SemCampo_MantemOAnterior()
        {
            var c = await CenarioAbertoAsync();
            var cliente = Cliente();
            (await PostAsync(cliente, c, Corpo(c, "fluxo", "qa", NotasValidas("/fica")))).Status.Should().Be(HttpStatusCode.OK);

            (await PostAsync(cliente, c, Corpo(c, "fluxo", "qa", null))).Status.Should().Be(HttpStatusCode.OK);

            (await InsumoAsync(c))!.Endpoints.Single().Caminho.Should().Be("/fica");
        }

        [Fact, DisplayName("7: sem notas e sem insumo gravado a leitura nao tem mudancas tecnicas (Insumo nulo)")]
        public async Task SemCampo_SemInsumo()
        {
            var c = await CenarioAbertoAsync();

            (await PostAsync(Cliente(), c, Corpo(c, "fluxo", "qa", null))).Status.Should().Be(HttpStatusCode.OK);

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            (await new NotasQuery(leitura).ObterAsync(c.Fluxo.Id, Ct)).Insumo.Should().BeNull();
        }

        public static IEnumerable<TheoryDataRow<string>> Invalidos => [
            new("endpoints-201"), new("rotas-201"), new("screenshots-21"), new("mudanca"), new("url-http"), new("tipo-errado")];

        private static JsonObject NotasInvalidas(string caso)
        {
            var n = NotasValidas();
            JsonArray Repetir(JsonNode o, int x) => new(Enumerable.Range(0, x).Select(_ => o.DeepClone()).ToArray());
            switch (caso)
            {
                case "endpoints-201": n["endpoints"] = Repetir(n["endpoints"]![0]!, 201); break;
                case "rotas-201": n["rotas"] = Repetir(n["rotas"]![0]!, 201); break;
                case "screenshots-21": n["screenshots"] = Repetir(n["screenshots"]![0]!, 21); break;
                case "mudanca": n["endpoints"]![0]!["mudanca"] = "renomeado"; break;
                case "url-http": n["screenshots"]![0]!["url"] = "http://img.exemplo/a.png"; break;
                default: n["endpoints"] = "nao-e-lista"; break;
            }
            return n;
        }

        [Theory, MemberData(nameof(Invalidos)), DisplayName("6: notas invalido responde 422 pipeline.corpo-invalido sem gravar nada (nem insumo, nem Analises) e sem repetir o texto")]
        public async Task Invalido_422(string caso)
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(), c, Corpo(c, "fluxo", "qa", NotasInvalidas(caso)));

            status.Should().Be((HttpStatusCode)422, texto);
            JsonNode.Parse(texto)!["errors"]![0]!["code"]!.GetValue<string>().Should().Be("pipeline.corpo-invalido");
            texto.Should().NotContain(Segredo);
            (await InsumoAsync(c)).Should().BeNull();
            (await AnalisesAsync(c)).Should().Be(0);
        }

        [Fact, DisplayName("6: notas em env production responde 422 sem gravar nada")]
        public async Task Production_422()
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(), c, Corpo(c, "promocao", "production", NotasValidas()));

            status.Should().Be((HttpStatusCode)422, texto);
            (await InsumoAsync(c)).Should().BeNull();
            (await AnalisesAsync(c)).Should().Be(0);
        }

        [Fact, DisplayName("14: Features:E5 desligada aceita o campo, responde 200 como na E4b e nao grava insumo")]
        public async Task FlagDesligada_Descarta()
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(e5: false), c, Corpo(c, "fluxo", "qa", NotasValidas()));

            status.Should().Be(HttpStatusCode.OK, texto);
            (await InsumoAsync(c)).Should().BeNull();
            (await AnalisesAsync(c)).Should().Be(1);
        }

        [Fact, DisplayName("5/14: texto de terceiro do campo notas nunca aparece em log (sucesso nem recusa)")]
        public async Task Log_SemTexto()
        {
            var c = await CenarioAbertoAsync();
            var cliente = Cliente();
            var invalida = NotasValidas();
            invalida["endpoints"]![0]!["mudanca"] = "renomeado";

            await PostAsync(cliente, c, Corpo(c, "fluxo", "qa", NotasValidas()));
            await PostAsync(cliente, c, Corpo(c, "fluxo", "qa", invalida));

            lock (_log.Linhas)
                _log.Linhas.Should().NotContain(l => l.Contains(Segredo));
        }

        [Fact, DisplayName("17: o documento OpenAPI pipeline-v2 descreve o corpo do resultado com o campo notas (endpoints, rotas, screenshots)")]
        public async Task OpenApi_ListaONotas()
        {
            var doc = JsonNode.Parse(await Cliente().GetStringAsync("/openapi/pipeline-v2.json", Ct))!;

            // O schema do corpo vem inline (o controller lê o corpo à mão; o transformer o publica no requestBody).
            var corpo = doc["paths"]!["/api/pipeline/v2/resultado"]!["post"]!["requestBody"]!["content"]!["application/json"]!["schema"]!;
            corpo["properties"]!.AsObject().Select(p => p.Key).Should().Contain(["notas", "analises", "env", "fluxo_id"]);
            corpo["properties"]!["notas"]!["properties"]!.AsObject().Select(p => p.Key).Should().Contain(["endpoints", "rotas", "screenshots"]);
            corpo["properties"]!["notas"]!["properties"]!["endpoints"]!["items"]!["properties"]!.AsObject().Select(p => p.Key).Should().Contain(["metodo", "caminho", "mudanca", "resumo"]);
        }
    }
}
