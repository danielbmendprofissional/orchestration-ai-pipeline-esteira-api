using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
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
    // X4.1: campo `backup` do `POST /api/pipeline/v2/resultado` fim a fim (id_token, handler real, PostgreSQL real).
    [Trait("Fatia", "X4")]
    public sealed class ResultadoBackupHttpX4Tests(PipelineApiReal api, InfraestruturaFixture infra) : IClassFixture<PipelineApiReal>
    {
        private const string Local = "/backups/local-de-terceiro-que-nao-vai-ao-log";
        private const string Nome = "nome-de-terceiro-20261226.dump";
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

        private HttpClient Cliente(bool x4 = true) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:X4", x4 ? "true" : "false");
            b.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(_log));
        }).CreateClient();

        private static JsonObject Backup(string nome = Nome, string local = Local) => new() { ["nome"] = nome, ["local"] = local };

        private static JsonObject Corpo(CenarioDePipeline c, string process, string env, JsonNode? backup) => new()
        {
            ["process"] = process, ["env"] = env,
            ["entrega_id"] = c.Entrega.PublicId.ToString(), ["fluxo_id"] = c.Fluxo.PublicId.ToString(),
            ["sha"] = CenarioDePipeline.Sha, ["projeto"] = c.Caminho, ["pipeline_id"] = "701",
            ["analises"] = new JsonArray(new JsonObject
            {
                ["fonte"] = "smoke", ["tipo"] = "ferramenta", ["escopo"] = "deploy", ["destino"] = "k8s-a", ["veredito"] = "aprovado", ["achados"] = new JsonArray()
            }),
            ["backup"] = backup
        };

        private async Task<(HttpStatusCode Status, string Texto)> PostAsync(HttpClient cliente, CenarioDePipeline c, JsonObject corpo, string rota = "resultado")
        {
            var pedido = new HttpRequestMessage(HttpMethod.Post, "/api/pipeline/v2/" + rota)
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

        private async Task<BackupPrePublicacaoEntity?> BackupNoBancoAsync(CenarioDePipeline c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<BackupPrePublicacaoEntity>().AsNoTracking().SingleOrDefaultAsync(b => b.FluxoId == c.Fluxo.Id, Ct);
        }

        private async Task<int> AnalisesAsync(CenarioDePipeline c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<AnaliseEntity>().CountAsync(a => a.FluxoId == c.Fluxo.Id, Ct);
        }

        [Theory, DisplayName("1: backup válido em production responde 200 e grava com a data do recebimento")]
        [InlineData("promocao")]
        [InlineData("fluxo")]
        public async Task ValidoGrava(string process)
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(), c, Corpo(c, process, "production", Backup()));

            status.Should().Be(HttpStatusCode.OK, texto);
            var backup = await BackupNoBancoAsync(c);
            backup.Should().NotBeNull();
            (backup!.Nome, backup.Local).Should().Be((Nome, Local));
            backup.FeitoEm.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));
        }

        [Fact, DisplayName("2: o segundo backup do mesmo Fluxo substitui o anterior; resultado sem backup não toca no gravado")]
        public async Task Substitui()
        {
            var c = await CenarioAbertoAsync();
            var cliente = Cliente();

            (await PostAsync(cliente, c, Corpo(c, "promocao", "production", Backup("um.dump", "/um")))).Status.Should().Be(HttpStatusCode.OK);
            var primeiro = (await BackupNoBancoAsync(c))!.FeitoEm;
            (await PostAsync(cliente, c, Corpo(c, "promocao", "production", Backup("dois.dump", "/dois")))).Status.Should().Be(HttpStatusCode.OK);
            (await PostAsync(cliente, c, Corpo(c, "promocao", "production", null))).Status.Should().Be(HttpStatusCode.OK);

            var backup = (await BackupNoBancoAsync(c))!;
            (backup.Nome, backup.Local).Should().Be(("dois.dump", "/dois"));
            backup.FeitoEm.Should().BeAfter(primeiro);
        }

        public static IEnumerable<TheoryDataRow<string>> Invalidos => [
            new("sem-nome"), new("nome-vazio"), new("nome-barra"), new("nome-201"), new("sem-local"), new("local-vazio"), new("local-501"), new("tipo-errado")];

        private static JsonNode BackupInvalido(string caso) => caso switch
        {
            "sem-nome" => new JsonObject { ["local"] = Local },
            "nome-vazio" => Backup(""),
            "nome-barra" => Backup("a/b"),
            "nome-201" => Backup(new string('a', 201)),
            "sem-local" => new JsonObject { ["nome"] = Nome },
            "local-vazio" => Backup(local: ""),
            "local-501" => Backup(local: new string('l', 501)),
            _ => JsonValue.Create("nao-e-objeto")!
        };

        [Theory, MemberData(nameof(Invalidos)), DisplayName("3: backup inválido responde 422 pipeline.corpo-invalido sem gravar nada")]
        public async Task Invalido_422(string caso)
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(), c, Corpo(c, "promocao", "production", BackupInvalido(caso)));

            status.Should().Be((HttpStatusCode)422, texto);
            JsonNode.Parse(texto)!["errors"]![0]!["code"]!.GetValue<string>().Should().Be("pipeline.corpo-invalido");
            texto.Should().NotContain(Local);
            (await BackupNoBancoAsync(c)).Should().BeNull();
            (await AnalisesAsync(c)).Should().Be(0);
        }

        [Theory, DisplayName("3: backup em env diferente de production responde 422 sem gravar nada")]
        [InlineData("fluxo", "qa")]
        [InlineData("promocao", "hml")]
        public async Task OutroEnv_422(string process, string env)
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(), c, Corpo(c, process, env, Backup()));

            status.Should().Be((HttpStatusCode)422, texto);
            JsonNode.Parse(texto)!["errors"]![0]!["code"]!.GetValue<string>().Should().Be("pipeline.corpo-invalido");
            (await BackupNoBancoAsync(c)).Should().BeNull();
            (await AnalisesAsync(c)).Should().Be(0);
        }

        [Theory, DisplayName("4: Features:X4 desligada aceita e descarta o campo (mesmo inválido ou em outro env)")]
        [InlineData("promocao", "production", Nome)]
        [InlineData("promocao", "production", "a/b")]
        [InlineData("fluxo", "qa", Nome)]
        public async Task FlagDesligada_Descarta(string process, string env, string nome)
        {
            var c = await CenarioAbertoAsync();

            var (status, texto) = await PostAsync(Cliente(x4: false), c, Corpo(c, process, env, Backup(nome)));

            status.Should().Be(HttpStatusCode.OK, texto);
            (await BackupNoBancoAsync(c)).Should().BeNull();
            (await AnalisesAsync(c)).Should().Be(1);
        }

        [Fact, DisplayName("O gate não lê o campo backup")]
        public async Task GateIgnora()
        {
            var c = await CenarioAbertoAsync();
            var corpo = Corpo(c, "promocao", "production", Backup());
            corpo["analises"]![0]!["escopo"] = "artefato";
            corpo["analises"]![0]!.AsObject().Remove("destino");

            var (status, texto) = await PostAsync(Cliente(), c, corpo, "gate");

            status.Should().Be(HttpStatusCode.OK, texto);
            (await BackupNoBancoAsync(c)).Should().BeNull();
        }

        [Fact, DisplayName("nome e local nunca aparecem em log (sucesso, substituição nem recusa)")]
        public async Task Log_SemTexto()
        {
            var c = await CenarioAbertoAsync();
            var cliente = Cliente();

            (await PostAsync(cliente, c, Corpo(c, "promocao", "production", Backup()))).Status.Should().Be(HttpStatusCode.OK);
            (await PostAsync(cliente, c, Corpo(c, "promocao", "production", Backup()))).Status.Should().Be(HttpStatusCode.OK);
            await PostAsync(cliente, c, Corpo(c, "fluxo", "qa", Backup()));

            lock (_log.Linhas)
                _log.Linhas.Should().NotContain(l => l.Contains(Nome) || l.Contains(Local));
        }

        [Fact, DisplayName("O documento OpenAPI pipeline-v2 descreve o campo backup (nome, local) no resultado")]
        public async Task OpenApi_ListaOBackup()
        {
            var doc = JsonNode.Parse(await Cliente().GetStringAsync("/openapi/pipeline-v2.json", Ct))!;

            var corpo = doc["paths"]!["/api/pipeline/v2/resultado"]!["post"]!["requestBody"]!["content"]!["application/json"]!["schema"]!;
            corpo["properties"]!["backup"]!["properties"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("nome", "local");
        }
    }
}
