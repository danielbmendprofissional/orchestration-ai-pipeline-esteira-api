using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Esteira.Integration.Tests.Entregas
{
    // X2.3, critério 11: o cartão "Aguardando você" traz o mesmo total de Decisões da caixa da E3b, e some sem a flag.
    [Trait("Fatia", "X2")]
    public sealed class PainelDeEntregasAguardandoX2Tests : IClassFixture<ApiDeTeste>, IAsyncDisposable
    {
        private const string Painel = "/api/v1/entregas/painel";
        private const string Contagem = "/api/v1/aguardando/contagem";

        private const string Prefixo = "X2-Aguardando";

        private readonly InfraestruturaFixture _infra;
        private readonly ApiDeTeste _api;

        public PainelDeEntregasAguardandoX2Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _api = api;
            _infra = infra;
        }

        private WebApplicationFactory<Program> Com(bool e3b)
            => _api.WithWebHostBuilder(b =>
            {
                foreach (var f in new[] { "X2", "E1c", "E1b", "E3", "E3c", "P1", "E4", "E7" })
                    b.UseSetting($"Features:{f}", "true");
                b.UseSetting("Features:E3b", e3b ? "true" : "false");
            });

        // Uma Entrega com o QA aguardando aprovação e uma pessoa com papel de Aprovador Técnico (que não a abriu).
        private async Task<(CenarioDoPainelX2 Cenario, string Aprovador)> CenarioComDecisaoAsync()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo, comPapel: false);
            var aprovador = $"sub-aprovador-{Guid.NewGuid():N}";
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(PapelAplicacaoEntity.Criar(c.Aplicacao.Id, aprovador, PapelAplicacao.AprovadorTecnico));
                await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            var projeto = await c.NovoProjetoAsync();
            var (_, fluxo) = await c.NovaEntregaAsync("Aguardando QA", DateTime.UtcNow, projeto);
            await c.EtapaAsync(fluxo, "qa", "aguardando-aprovacao", DateTime.UtcNow);
            return (c, aprovador);
        }

        private static async Task<JsonObject> LerAsync(WebApplicationFactory<Program> api, string rota, string sub)
        {
            var r = await ExcecoesHttp.EnviarAsync(api, HttpMethod.Get, rota, await ExcecoesHttp.SessaoAsync(api, sub, []));
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await ExcecoesHttp.JsonAsync(r)).AsObject();
        }

        [Fact, DisplayName("Critério 11: com a E3b ligada, aguardandoVoce traz o mesmo total de Decisões da caixa da pessoa e o total por tipo")]
        public async Task ComE3bLigada()
        {
            var (_, aprovador) = await CenarioComDecisaoAsync();
            var api = Com(e3b: true);

            var caixa = await LerAsync(api, Contagem, aprovador);
            var cartao = (await LerAsync(api, Painel, aprovador))["indicadores"]!["aguardandoVoce"]!;

            caixa["decisoes"]!.GetValue<int>().Should().Be(1);
            cartao["total"]!.GetValue<int>().Should().Be(caixa["decisoes"]!.GetValue<int>());
            var porTipo = cartao["porTipo"]!.AsArray();
            porTipo.Should().ContainSingle();
            porTipo[0]!["tipo"]!.GetValue<string>().Should().Be("aprovar-etapa");
            porTipo[0]!["total"]!.GetValue<int>().Should().Be(1);
        }

        [Fact, DisplayName("Critério 11: com a E3b desligada, aguardandoVoce é omitido")]
        public async Task ComE3bDesligada()
        {
            var (_, aprovador) = await CenarioComDecisaoAsync();

            var indicadores = (await LerAsync(Com(e3b: false), Painel, aprovador))["indicadores"]!.AsObject();

            indicadores.ContainsKey("aguardandoVoce").Should().BeFalse();
            indicadores.ContainsKey("abertas").Should().BeTrue();
        }

        [Fact, DisplayName("O cartão segue o filtro de Aplicação da tela")]
        public async Task SegueOFiltro()
        {
            var (c, aprovador) = await CenarioComDecisaoAsync();
            var api = Com(e3b: true);

            async Task<int> TotalAsync(Guid aplicacao)
                => (await LerAsync(api, $"{Painel}?aplicacaoId={aplicacao}", aprovador))["indicadores"]!["aguardandoVoce"]!["total"]!.GetValue<int>();

            (await TotalAsync(c.Aplicacao.PublicId)).Should().Be(1);
            (await TotalAsync(Guid.NewGuid())).Should().Be(0);
        }

        public async ValueTask DisposeAsync() => await ResiduoX2.EncerrarAsync(_infra, Prefixo);
    }
}
