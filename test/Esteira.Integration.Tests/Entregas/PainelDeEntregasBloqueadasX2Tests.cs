using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Esteira.Integration.Tests.Entregas
{
    // X2.3, critério 10: bloqueadas ou com falha, com PostgreSQL real e sessão simulada.
    [Trait("Fatia", "X2")]
    public sealed class PainelDeEntregasBloqueadasX2Tests : IClassFixture<ApiDeTeste>, IAsyncDisposable
    {
        private const string Rota = "/api/v1/entregas/painel";

        private const string Prefixo = "X2-Bloqueadas";

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;

        public PainelDeEntregasBloqueadasX2Tests(ApiDeTeste api, InfraestruturaFixture infra)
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

        [Fact, DisplayName("Critério 10: conta Etapa Bloqueada ou Falhou de Entrega aberta, total completo e até 3 nomes (mais recentes primeiro) com o código da falha")]
        public async Task TotalCompletoComTresNomes()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync();
            var agora = DateTime.UtcNow;

            var alvos = new List<(Guid Id, string Nome, string Motivo)>();
            for (var i = 0; i < 4; i++)
            {
                var (id, fluxo) = await c.NovaEntregaAsync($"Bloqueada {i}", agora.AddHours(-10 + i), projeto);
                var motivo = $"gate.motivo-{i}";
                await c.EtapaAsync(fluxo, "qa", i % 2 == 0 ? "bloqueada" : "falhou", agora, motivo);
                alvos.Add((id, $"Bloqueada {i}", motivo));
            }

            var (_, saudavel) = await c.NovaEntregaAsync("Saudável", agora, projeto);
            await c.EtapaAsync(saudavel, "qa", "executando", agora);

            var (_, superado) = await c.NovaEntregaAsync("Superado", agora, projeto);
            await c.EtapaAsync(superado, "qa", "bloqueada", agora, "gate.superado");
            await c.SuperarAsync(superado);

            var (_, cancelada) = await c.NovaEntregaAsync("Cancelada", agora, projeto);
            await c.EtapaAsync(cancelada, "qa", "bloqueada", agora, "gate.cancelada");
            await c.CancelarEntregaAsync(cancelada);

            var alheia = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo, comPapel: false);
            var projetoAlheio = await alheia.NovoProjetoAsync();
            var (_, alheio) = await alheia.NovaEntregaAsync("Alheia", agora, projetoAlheio);
            await alheia.EtapaAsync(alheio, "qa", "bloqueada", agora, "gate.alheia");

            var cartao = (await PainelAsync(c))["indicadores"]!["bloqueadasOuComFalha"]!;

            cartao["total"]!.GetValue<int>().Should().Be(4);
            var entregas = cartao["entregas"]!.AsArray();
            entregas.Select(e => e!["nome"]!.GetValue<string>()).Should().Equal("Bloqueada 3", "Bloqueada 2", "Bloqueada 1");
            entregas.Select(e => e!["motivo"]!.GetValue<string>()).Should().Equal("gate.motivo-3", "gate.motivo-2", "gate.motivo-1");
            entregas.Select(e => e!["id"]!.GetValue<Guid>()).Should().Equal(alvos[3].Id, alvos[2].Id, alvos[1].Id);
        }

        [Fact, DisplayName("Critério 10: sem Etapa bloqueada ou com falha, total zero e lista vazia")]
        public async Task SemBloqueadas()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync();
            await c.NovaEntregaAsync("Saudável", DateTime.UtcNow, projeto);

            var cartao = (await PainelAsync(c))["indicadores"]!["bloqueadasOuComFalha"]!;

            cartao["total"]!.GetValue<int>().Should().Be(0);
            cartao["entregas"]!.AsArray().Should().BeEmpty();
        }

        public async ValueTask DisposeAsync() => await ResiduoX2.EncerrarAsync(_infra, Prefixo);
    }
}
