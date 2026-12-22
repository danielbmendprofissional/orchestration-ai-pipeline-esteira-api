using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Esteira.Integration.Tests.Entregas
{
    // X2 (review): Fluxo cancelado (E6) sai do painel inteiro, como o Superado; e a decisão `Avisou` do gate não é contada.
    [Trait("Fatia", "X2")]
    public sealed class PainelDeEntregasFluxoCanceladoX2Tests : IClassFixture<ApiDeTeste>
    {
        private const string Rota = "/api/v1/entregas/painel";
        private const string Prefixo = "X2-FluxoCancelado";

        private static readonly DateTime Seg = DateTime.UtcNow.Date.AddDays(-(((int)DateTime.UtcNow.DayOfWeek + 6) % 7));

        private static DateTime Semana(int deslocamento) => DateTime.SpecifyKind(Seg.AddDays(7 * deslocamento), DateTimeKind.Utc);

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;

        public PainelDeEntregasFluxoCanceladoX2Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:X2", "true");
                b.UseSetting("Features:E1c", "true");
                b.UseSetting("Features:E1b", "true");
            });
        }

        private async Task<JsonObject> PainelAsync(CenarioDoPainelX2 c)
        {
            var r = await ExcecoesHttp.EnviarAsync(_api, HttpMethod.Get, Rota, await ExcecoesHttp.SessaoAsync(_api, c.Sub, []));
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await ExcecoesHttp.JsonAsync(r)).AsObject();
        }

        private static string Chave(DateTime segunda) => segunda.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static JsonNode Semanal(JsonObject painel, string lista, int semana)
            => painel[lista]!.AsArray().Single(s => s!["semana"]!.GetValue<string>() == Chave(Semana(semana)))!;

        [Fact, DisplayName("Fluxo cancelado com Etapa Bloqueada ou Falhou não conta em bloqueadas ou com falha")]
        public async Task BloqueadasIgnoraFluxoCancelado()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync();
            var agora = DateTime.UtcNow;
            var (_, cancelado) = await c.NovaEntregaAsync("Fluxo cancelado", agora, projeto);
            await c.EtapaAsync(cancelado, "qa", "bloqueada", agora, "gate.cancelado");
            await c.CancelarFluxoAsync(cancelado);
            var (_, falhou) = await c.NovaEntregaAsync("Falhou", agora, projeto);
            await c.EtapaAsync(falhou, "qa", "falhou", agora, "gate.falhou");

            var cartao = (await PainelAsync(c))["indicadores"]!["bloqueadasOuComFalha"]!;

            cartao["total"]!.GetValue<int>().Should().Be(1);
            cartao["entregas"]!.AsArray().Select(e => e!["nome"]!.GetValue<string>()).Should().Equal("Falhou");
        }

        [Fact, DisplayName("O QA não aparece ocupado nem bloqueado por Fluxo cancelado")]
        public async Task QaIgnoraFluxoCancelado()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync("qa-cancelado");
            var agora = DateTime.UtcNow;
            var (_, fluxo) = await c.NovaEntregaAsync("QA de Fluxo cancelado", agora, projeto);
            await c.EtapaAsync(fluxo, "qa", "executando", agora);
            await c.CancelarFluxoAsync(fluxo);

            var linha = (await PainelAsync(c))["ambientes"]!.AsArray().Single(a => a!["projeto"]!["nome"]!.GetValue<string>() == "qa-cancelado")!;

            linha["qa"]!["estado"]!.GetValue<string>().Should().Be("livre");
        }

        [Fact, DisplayName("Fluxo cancelado fica fora da publicação, do tempo até produção, do tempo por Etapa e do gate")]
        public async Task IndicadoresIgnoramFluxoCancelado()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync();
            var t = Semana(-1);

            var bom = (await c.NovaEntregaAsync("Bom", t, projeto)).FluxoId;
            await c.EtapaAsync(bom, "qa", "concluido", t.AddHours(2));
            await c.EtapaAsync(bom, "prd", "concluido", t.AddHours(10));
            await c.DecidirGateAsync(bom, AmbienteDeploy.Qa, DecisaoGate.Liberado, t.AddHours(1), 1);

            var cancelado = (await c.NovaEntregaAsync("Cancelado", t, projeto)).FluxoId;
            await c.EtapaAsync(cancelado, "qa", "concluido", t.AddHours(20));
            await c.EtapaAsync(cancelado, "prd", "concluido", t.AddHours(100));
            await c.DecidirGateAsync(cancelado, AmbienteDeploy.Qa, DecisaoGate.Bloqueado, t.AddHours(1), 2);
            await c.CancelarFluxoAsync(cancelado);

            var painel = await PainelAsync(c);

            Semanal(painel, "publicacoesPorSemana", -1)["total"]!.GetValue<int>().Should().Be(1);
            var gate = Semanal(painel, "gatePorSemana", -1);
            (gate["liberado"]!.GetValue<int>(), gate["bloqueado"]!.GetValue<int>()).Should().Be((1, 0));
            var ate = painel["indicadores"]!["tempoMedioAteProducao"]!;
            ate["amostra"]!.GetValue<int>().Should().Be(1);
            ate["horas"]!.GetValue<double>().Should().BeApproximately(10, 0.001);
            var qa = painel["tempoPorEtapa"]!.AsArray().Single(x => x!["etapa"]!.GetValue<string>() == "qa")!;
            qa["amostra"]!.GetValue<int>().Should().Be(1);
            qa["horas"]!.GetValue<double>().Should().BeApproximately(2, 0.001);
        }

        [Fact, DisplayName("A decisão Avisou do gate não é contada: nem liberação nem bloqueio")]
        public async Task AvisouNaoEntraNoGate()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync();
            var t = Semana(-1);
            var fluxo = (await c.NovaEntregaAsync("Avisada", t, projeto)).FluxoId;
            await c.DecidirGateAsync(fluxo, AmbienteDeploy.Qa, DecisaoGate.Avisou, t.AddHours(1), 1);
            await c.DecidirGateAsync(fluxo, AmbienteDeploy.Hml, DecisaoGate.Liberado, t.AddHours(2), 2);

            var gate = Semanal(await PainelAsync(c), "gatePorSemana", -1);

            (gate["liberado"]!.GetValue<int>(), gate["bloqueado"]!.GetValue<int>()).Should().Be((1, 0));
        }
    }
}
