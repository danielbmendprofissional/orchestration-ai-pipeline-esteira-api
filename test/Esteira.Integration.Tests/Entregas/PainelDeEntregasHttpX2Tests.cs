using System.ComponentModel;
using System.Globalization;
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

namespace Esteira.Integration.Tests.Entregas
{
    // X2.1, critérios 1 a 5: GET /api/v1/entregas/painel com sessão e PostgreSQL real.
    [Trait("Fatia", "X2")]
    public sealed class PainelDeEntregasHttpX2Tests : IClassFixture<ApiDeTeste>, IAsyncDisposable
    {
        private const string Rota = "/api/v1/entregas/painel";

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly ApiDeTeste _api;
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;

        public PainelDeEntregasHttpX2Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _api = api;
            _infra = infra;
            _ligada = Com("true", "true", "true");
        }

        private WebApplicationFactory<Program> Com(string x2, string e1c, string e1b)
            => _api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:X2", x2);
                b.UseSetting("Features:E1c", e1c);
                b.UseSetting("Features:E1b", e1b);
            });

        private Task<string> SessaoAsync(string sub, params string[] perfis) => ExcecoesHttp.SessaoAsync(_ligada, sub, perfis);

        private static string Sub() => $"sub-x2-{Guid.NewGuid():N}";

        private static async Task<JsonObject> PainelAsync(HttpResponseMessage r)
        {
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await ExcecoesHttp.JsonAsync(r)).AsObject();
        }

        // Uma Aplicação com um Projeto e `entregas` Entregas abertas; o `sub`, quando dado, recebe o papel nela.
        private async Task<AplicacaoEntity> AplicacaoAsync(string? sub, int entregas)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var aplicacao = AplicacaoEntity.Criar("X2-Http|App", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
            var pessoa = PessoaEntity.Criar(Guid.NewGuid().ToString(), "Fulano", "f@x.com", CenarioDeEntrega.T0);
            ctx.AddRange(aplicacao, pessoa);
            await ctx.SaveChangesAsync(Ct);

            var projeto = ProjetoEntity.Criar(aplicacao.Id, ContextoDoCadastro.IdUnico(), "g/api", "api", Stack.Dotnet);
            ctx.Add(projeto);
            if (sub is not null)
                ctx.Add(PapelAplicacaoEntity.Criar(aplicacao.Id, sub, PapelAplicacao.Membro));
            await ctx.SaveChangesAsync(Ct);

            for (var i = 0; i < entregas; i++)
            {
                var fluxo = new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]);
                var entrega = EntregaEntity.Abrir(aplicacao, pessoa, [fluxo], DateTime.UtcNow, "Entrega X2").Value;
                await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            return aplicacao;
        }

        private static void DeveEstarVazio(JsonObject painel)
        {
            painel["indicadores"]!["abertas"]!["total"]!.GetValue<int>().Should().Be(0);
            painel["indicadores"]!["abertas"]!["aplicacoes"]!.GetValue<int>().Should().Be(0);
            painel["publicacoesPorSemana"]!.AsArray().Should().OnlyContain(s => s!["total"]!.GetValue<int>() == 0);
            painel["ambientes"]!.AsArray().Should().BeEmpty();
        }

        [Fact, DisplayName("Critério 1: quem tem papel conta só as Entregas das suas Aplicações")]
        public async Task SoAsAplicacoesComPapel()
        {
            var sub = Sub();
            await AplicacaoAsync(sub, 2);
            await AplicacaoAsync(Sub(), 3);

            var painel = await PainelAsync(await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, Rota, await SessaoAsync(sub)));

            painel["indicadores"]!["abertas"]!["total"]!.GetValue<int>().Should().Be(2);
            painel["indicadores"]!["abertas"]!["aplicacoes"]!.GetValue<int>().Should().Be(1);
        }

        [Fact, DisplayName("Critério 1: o filtro de Aplicação só restringe o que o papel já deixa ver")]
        public async Task FiltroRestringeDentroDoPapel()
        {
            var sub = Sub();
            var uma = await AplicacaoAsync(sub, 2);
            await AplicacaoAsync(sub, 4);

            var painel = await PainelAsync(await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, $"{Rota}?aplicacaoId={uma.PublicId}", await SessaoAsync(sub)));

            painel["indicadores"]!["abertas"]!["total"]!.GetValue<int>().Should().Be(2);
            painel["indicadores"]!["abertas"]!["aplicacoes"]!.GetValue<int>().Should().Be(1);
        }

        [Fact, DisplayName("Critério 1: o MOR conta as Entregas de todas as Aplicações")]
        public async Task MorVeTodas()
        {
            await AplicacaoAsync(null, 1);
            await AplicacaoAsync(null, 1);

            var painel = await PainelAsync(await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, Rota, await SessaoAsync(Sub(), "mor")));

            painel["indicadores"]!["abertas"]!["total"]!.GetValue<int>().Should().BeGreaterThanOrEqualTo(2);
            painel["indicadores"]!["abertas"]!["aplicacoes"]!.GetValue<int>().Should().BeGreaterThanOrEqualTo(2);
        }

        [Fact, DisplayName("Critério 2: aplicacaoId sem papel responde o painel vazio, sem 403 nem 404")]
        public async Task AplicacaoSemPapelVazio()
        {
            var sub = Sub();
            await AplicacaoAsync(sub, 1);
            var alheia = await AplicacaoAsync(Sub(), 2);

            var painel = await PainelAsync(await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, $"{Rota}?aplicacaoId={alheia.PublicId}", await SessaoAsync(sub)));

            DeveEstarVazio(painel);
        }

        [Fact, DisplayName("Critério 2: aplicacaoId inexistente responde o painel vazio, sem 403 nem 404")]
        public async Task AplicacaoInexistenteVazio()
        {
            var painel = await PainelAsync(await ExcecoesHttp.EnviarAsync(
                _ligada, HttpMethod.Get, $"{Rota}?aplicacaoId={Guid.NewGuid()}", await SessaoAsync(Sub(), "mor")));

            DeveEstarVazio(painel);
        }

        [Fact, DisplayName("Critério 3: sem sessão responde 401")]
        public async Task SemSessao()
            => (await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, Rota, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        [Theory, DisplayName("Critério 4: sem Features:X2 (ou E1c, ou E1b) a rota não existe (404 sem corpo)")]
        [InlineData("", "true", "true")]
        [InlineData("false", "true", "true")]
        [InlineData("true", "", "true")]
        [InlineData("true", "true", "")]
        public async Task FlagDesligada(string x2, string e1c, string e1b)
        {
            var api = Com(x2, e1c, e1b);
            var sessao = await ExcecoesHttp.SessaoAsync(api, Sub(), "mor");

            var r = await ExcecoesHttp.EnviarAsync(api, HttpMethod.Get, Rota, sessao);

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
        }

        [Fact, DisplayName("Critério 5: 8 semanas, da mais antiga para a atual, segundas yyyy-MM-dd, com zero nas sem dado")]
        public async Task OitoSemanas()
        {
            var antes = SegundaDe(DateTime.UtcNow);
            var painel = await PainelAsync(await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, Rota, await SessaoAsync(Sub())));
            var depois = SegundaDe(DateTime.UtcNow);

            var esperadas = Enumerable.Range(0, 8).Select(i => antes.AddDays(7 * (i - 7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToList();
            var publicacoes = painel["publicacoesPorSemana"]!.AsArray();
            var gate = painel["gatePorSemana"]!.AsArray();

            publicacoes.Should().HaveCount(8);
            gate.Should().HaveCount(8);
            if (antes == depois)
            {
                publicacoes.Select(s => s!["semana"]!.GetValue<string>()).Should().Equal(esperadas);
                gate.Select(s => s!["semana"]!.GetValue<string>()).Should().Equal(esperadas);
            }

            publicacoes.Should().OnlyContain(s => s!["total"]!.GetValue<int>() == 0);
            gate.Should().OnlyContain(s => s!["liberado"]!.GetValue<int>() == 0 && s["bloqueado"]!.GetValue<int>() == 0);
        }

        [Fact, DisplayName("Contrato: indicadores, semanas, tempo por Etapa (5 Etapas) e ambientes, na forma final")]
        public async Task Contrato()
        {
            var painel = await PainelAsync(await ExcecoesHttp.EnviarAsync(_ligada, HttpMethod.Get, Rota, await SessaoAsync(Sub())));

            painel.Select(p => p.Key).Should().BeEquivalentTo("indicadores", "publicacoesPorSemana", "gatePorSemana", "tempoPorEtapa", "ambientes");
            var indicadores = painel["indicadores"]!.AsObject();
            indicadores.Select(p => p.Key).Should().BeEquivalentTo("abertas", "bloqueadasOuComFalha", "tempoMedioAteProducao");
            indicadores["abertas"]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("total", "aplicacoes");
            indicadores["bloqueadasOuComFalha"]!["total"]!.GetValue<int>().Should().Be(0);
            indicadores["bloqueadasOuComFalha"]!["entregas"]!.AsArray().Should().BeEmpty();
            indicadores["tempoMedioAteProducao"]!["horas"].Should().BeNull();
            indicadores["tempoMedioAteProducao"]!["amostra"]!.GetValue<int>().Should().Be(0);

            painel["publicacoesPorSemana"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("semana", "total");
            painel["gatePorSemana"]![0]!.AsObject().Select(p => p.Key).Should().BeEquivalentTo("semana", "liberado", "bloqueado");

            var tempos = painel["tempoPorEtapa"]!.AsArray();
            tempos.Select(t => t!["etapa"]!.GetValue<string>()).Should().Equal("abertura", "qa", "hml", "prd", "liberacao");
            tempos.Should().OnlyContain(t => t!["horas"] == null && t["amostra"]!.GetValue<int>() == 0);
            painel["ambientes"]!.AsArray().Should().BeEmpty();
        }

        private static DateTime SegundaDe(DateTime utc)
            => utc.Date.AddDays(-(((int)utc.DayOfWeek + 6) % 7));

        public async ValueTask DisposeAsync() => await ResiduoX2.EncerrarAsync(_infra, "X2-Http");
    }
}
