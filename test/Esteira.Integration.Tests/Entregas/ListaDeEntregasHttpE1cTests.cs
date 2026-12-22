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

namespace Esteira.Integration.Tests.Entregas
{
    // E1c.1, critérios 1, 3, 4, 5 e 9: GET /api/v1/entregas com sessão e PostgreSQL real.
    [Trait("Fatia", "E1c")]
    public sealed class ListaDeEntregasHttpE1cTests : IClassFixture<ApiDeTeste>
    {
        private const string Rota = "/api/v1/entregas";

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly ApiDeTeste _api;
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;

        public ListaDeEntregasHttpE1cTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _api = api;
            _infra = infra;
            _ligada = Com("true", "true");
        }

        private WebApplicationFactory<Program> Com(string e1c, string e1b)
            => _api.WithWebHostBuilder(b => { b.UseSetting("Features:E1c", e1c); b.UseSetting("Features:E1b", e1b); });

        private static Task<HttpResponseMessage> GetAsync(
            WebApplicationFactory<Program> api, string url, string? sessao, int? pagina = null, int? tamanho = null)
            => ExcecoesHttp.EnviarAsync(api, HttpMethod.Get, url, sessao, pagina: pagina, tamanho: tamanho);

        private Task<string> SessaoAsync(string sub, params string[] perfis) => ExcecoesHttp.SessaoAsync(_ligada, sub, perfis);

        private static string Sub() => $"sub-e1c-{Guid.NewGuid():N}";

        // Uma Aplicação com um Projeto e uma Entrega por data; o `sub`, quando dado, recebe o papel nela.
        private async Task<(AplicacaoEntity Aplicacao, ProjetoEntity Projeto, List<EntregaEntity> Entregas)> AplicacaoAsync(
            string? sub, params DateTime[] abertas)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var aplicacao = AplicacaoEntity.Criar("App E1c", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
            var pessoa = PessoaEntity.Criar(Guid.NewGuid().ToString(), "Fulano", "f@x.com", CenarioDeEntrega.T0);
            ctx.AddRange(aplicacao, pessoa);
            await ctx.SaveChangesAsync(Ct);

            var projeto = ProjetoEntity.Criar(aplicacao.Id, ContextoDoCadastro.IdUnico(), "g/api", "api", Stack.Dotnet);
            ctx.Add(projeto);
            if (sub is not null)
                ctx.Add(PapelAplicacaoEntity.Criar(aplicacao.Id, sub, PapelAplicacao.Membro));
            await ctx.SaveChangesAsync(Ct);

            var entregas = new List<EntregaEntity>();
            foreach (var abertaEm in abertas)
            {
                var fluxo = new FluxoDaEntrega(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true), new FatiaDaEntrega("B3", false)]);
                var entrega = EntregaEntity.Abrir(aplicacao, pessoa, [fluxo], abertaEm, "Entrega E1c").Value;
                await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
                await ctx.SaveChangesAsync(Ct);
                entregas.Add(entrega);
            }

            return (aplicacao, projeto, entregas);
        }

        private static async Task<List<Guid>> IdsAsync(HttpResponseMessage r)
            => (await ExcecoesHttp.JsonAsync(r)).AsArray().Select(i => i!["id"]!.GetValue<Guid>()).ToList();

        private static string Header(HttpResponseMessage r, string nome) => r.Headers.GetValues(nome).Single();

        private static DateTime Dia(int ano, int dia) => new(ano, 1, dia, 10, 0, 0, DateTimeKind.Utc);

        [Fact, DisplayName("Critério 1: quem tem papel vê só as Entregas das suas Aplicações")]
        public async Task SoAsAplicacoesComPapel()
        {
            var sub = Sub();
            var minha = await AplicacaoAsync(sub, Dia(2026, 1));
            var alheia = await AplicacaoAsync(Sub(), Dia(2026, 2));

            var r = await GetAsync(_ligada, Rota, await SessaoAsync(sub), tamanho: 100);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            (await IdsAsync(r)).Should().Equal(minha.Entregas[0].PublicId).And.NotContain(alheia.Entregas[0].PublicId);
            Header(r, "X-Total-Count").Should().Be("1");
        }

        [Fact, DisplayName("Critério 1: quem não tem papel em Aplicação nenhuma recebe lista vazia")]
        public async Task SemPapelVazia()
        {
            await AplicacaoAsync(Sub(), Dia(2026, 1));

            var r = await GetAsync(_ligada, Rota, await SessaoAsync(Sub()));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            (await IdsAsync(r)).Should().BeEmpty();
            Header(r, "X-Total-Count").Should().Be("0");
        }

        [Fact, DisplayName("Critério 1: o MOR vê as Entregas de todas as Aplicações")]
        public async Task MorVeTodas()
        {
            // Datas no futuro: o banco é do assembly, e estas precisam vir na primeira página.
            var uma = await AplicacaoAsync(null, Dia(2200, 1));
            var outra = await AplicacaoAsync(null, Dia(2200, 2));

            var r = await GetAsync(_ligada, Rota, await SessaoAsync(Sub(), "mor"), tamanho: 100);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            (await IdsAsync(r)).Should().Contain([uma.Entregas[0].PublicId, outra.Entregas[0].PublicId]);
        }

        [Fact, DisplayName("Critério 3: sem sessão responde 401")]
        public async Task SemSessao()
            => (await GetAsync(_ligada, Rota, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        [Fact, DisplayName("Critério 4: array puro, headers X-* e da aberta há menos tempo para a mais antiga")]
        public async Task PaginadaPorAbertura()
        {
            var sub = Sub();
            // Gravadas fora de ordem: a ordem da resposta vem de AbertaEm, não do id.
            var a = await AplicacaoAsync(sub, Dia(2026, 2), Dia(2026, 3), Dia(2026, 1));
            var sessao = await SessaoAsync(sub);

            var primeira = await GetAsync(_ligada, Rota, sessao, pagina: 1, tamanho: 2);
            var segunda = await GetAsync(_ligada, Rota, sessao, pagina: 2, tamanho: 2);

            primeira.StatusCode.Should().Be(HttpStatusCode.OK);
            (await IdsAsync(primeira)).Should().Equal(a.Entregas[1].PublicId, a.Entregas[0].PublicId);
            (await IdsAsync(segunda)).Should().Equal(a.Entregas[2].PublicId);
            Header(segunda, "X-Total-Count").Should().Be("3");
            Header(segunda, "X-Total-Pages").Should().Be("2");
            Header(segunda, "X-Page").Should().Be("2");
            Header(segunda, "X-Page-Size").Should().Be("2");
        }

        [Fact, DisplayName("Critério 4: empate em AbertaEm desempata pelo Id (a gravada depois vem primeiro)")]
        public async Task EmpateDesempataPeloId()
        {
            var sub = Sub();
            var a = await AplicacaoAsync(sub, Dia(2026, 1), Dia(2026, 1), Dia(2026, 1));

            var r = await GetAsync(_ligada, Rota, await SessaoAsync(sub));

            (await IdsAsync(r)).Should().Equal(a.Entregas[2].PublicId, a.Entregas[1].PublicId, a.Entregas[0].PublicId);
        }

        [Fact, DisplayName("Contrato do item: nomes, Aplicação, situação, estado, Fatias e Fluxos com as Etapas")]
        public async Task ContratoDoItem()
        {
            var sub = Sub();
            var a = await AplicacaoAsync(sub, Dia(2026, 1));
            var entrega = a.Entregas[0];

            var r = await GetAsync(_ligada, Rota, await SessaoAsync(sub));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var item = (await ExcecoesHttp.JsonAsync(r)).AsArray().Single()!.AsObject();
            item.Select(p => p.Key).Should().BeEquivalentTo(
                "id", "nome", "aplicacao", "situacao", "estado", "vezDe", "atualizadaEm", "fatias", "fluxos", "tipo");
            item["id"]!.GetValue<Guid>().Should().Be(entrega.PublicId);
            item["nome"]!.GetValue<string>().Should().Be("Entrega E1c");
            item["aplicacao"]!["id"]!.GetValue<Guid>().Should().Be(a.Aplicacao.PublicId);
            item["aplicacao"]!["nome"]!.GetValue<string>().Should().Be("App E1c");
            item["situacao"]!.GetValue<string>().Should().Be("aberta");
            item["estado"]!.GetValue<string>().Should().Be("em-andamento");
            item["vezDe"].Should().BeNull();
            item["atualizadaEm"]!.GetValue<DateTime>().Should().Be(Dia(2026, 1));
            item["fatias"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal("B2", "B3");

            var fluxo = item["fluxos"]!.AsArray().Single()!.AsObject();
            fluxo.Select(p => p.Key).Should().BeEquivalentTo("projeto", "estado", "versao", "etapas", "cancelado");
            fluxo["cancelado"]!.GetValue<bool>().Should().BeFalse();
            fluxo["projeto"]!["id"]!.GetValue<Guid>().Should().Be(a.Projeto.PublicId);
            fluxo["projeto"]!["nome"]!.GetValue<string>().Should().Be("api");
            fluxo["estado"]!.GetValue<string>().Should().Be("em-andamento");
            fluxo["versao"].Should().BeNull();
            var etapas = fluxo["etapas"]!.AsArray();
            etapas.Select(e => e!["etapa"]!.GetValue<string>()).Should().Equal("abertura", "qa", "hml", "prd");
            etapas.Should().OnlyContain(e => e!.AsObject().Count == 2 && e["estado"]!.GetValue<string>().Length > 0);
        }

        [Theory, DisplayName("Critério 5: paginação inválida responde 400, sem corrigir")]
        [InlineData("", 0, null, "paginacao.pagina-invalida")]
        [InlineData("", null, 0, "paginacao.tamanho-invalido")]
        [InlineData("", null, 101, "paginacao.tamanho-invalido")]
        [InlineData("?order=cima", null, null, "paginacao.sentido-invalido")]
        [InlineData("?sort=inexistente", null, null, "paginacao.ordenacao-invalida")]
        public async Task PaginacaoInvalida(string query, int? pagina, int? tamanho, string codigo)
        {
            var sub = Sub();
            await AplicacaoAsync(sub, Dia(2026, 1));

            var r = await GetAsync(_ligada, Rota + query, await SessaoAsync(sub), pagina, tamanho);

            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ExcecoesHttp.CodigoAsync(r)).Should().Be(codigo);
        }

        [Theory, DisplayName("Critério 9: sem Features:E1c (ou sem Features:E1b) a rota não existe (404)")]
        [InlineData("", "true")]
        [InlineData("false", "true")]
        [InlineData("true", "")]
        public async Task FlagDesligada(string e1c, string e1b)
        {
            var api = Com(e1c, e1b);
            var sessao = await ExcecoesHttp.SessaoAsync(api, Sub(), "mor");

            var r = await GetAsync(api, Rota, sessao);

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
        }
    }
}
