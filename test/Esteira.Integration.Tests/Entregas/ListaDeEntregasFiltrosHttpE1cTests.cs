using System.ComponentModel;
using System.Net;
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
    // E1c.2, critérios 2, 6 e 7: grupo, contagens, filtro de Aplicação e busca, com sessão e PostgreSQL real.
    [Trait("Fatia", "E1c")]
    public sealed class ListaDeEntregasFiltrosHttpE1cTests : IClassFixture<ApiDeTeste>
    {
        private const string Rota = "/api/v1/entregas";

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;

        public ListaDeEntregasFiltrosHttpE1cTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b => { b.UseSetting("Features:E1c", "true"); b.UseSetting("Features:E1b", "true"); });
        }

        private static string Sub() => $"sub-e1c-{Guid.NewGuid():N}";

        private Task<string> SessaoAsync(string sub, params string[] perfis) => ExcecoesHttp.SessaoAsync(_api, sub, perfis);

        private Task<HttpResponseMessage> GetAsync(string url, string sessao)
            => ExcecoesHttp.EnviarAsync(_api, HttpMethod.Get, url, sessao, tamanho: 100);

        private async Task<List<Guid>> IdsAsync(string query, string sessao)
        {
            var r = await GetAsync(Rota + query, sessao);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var ids = (await ExcecoesHttp.JsonAsync(r)).AsArray().Select(i => i!["id"]!.GetValue<Guid>()).ToList();
            r.Headers.GetValues("X-Total-Count").Single().Should().Be(ids.Count.ToString());
            return ids;
        }

        private async Task<(int Abertas, int Concluidas, int Canceladas, int Todas)> ContagensAsync(string query, string sessao)
        {
            var r = await GetAsync(Rota + "/contagens" + query, sessao);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = (await ExcecoesHttp.JsonAsync(r)).AsObject();
            json.Select(p => p.Key).Should().BeEquivalentTo("abertas", "concluidas", "canceladas", "todas");
            return (json["abertas"]!.GetValue<int>(), json["concluidas"]!.GetValue<int>(),
                json["canceladas"]!.GetValue<int>(), json["todas"]!.GetValue<int>());
        }

        private static void Definir(object alvo, string propriedade, object valor)
            => alvo.GetType().GetProperty(propriedade)!.SetValue(alvo, valor);

        // Uma Aplicação com dois Projetos; o `sub`, quando dado, é membro dela.
        private sealed record App(AplicacaoEntity Aplicacao, PessoaEntity Pessoa, ProjetoEntity Api, ProjetoEntity Web);

        private async Task<App> AplicacaoAsync(string? sub)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var aplicacao = AplicacaoEntity.Criar("App E1c", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
            var pessoa = PessoaEntity.Criar(Guid.NewGuid().ToString(), "Fulano", "f@x.com", CenarioDeEntrega.T0);
            ctx.AddRange(aplicacao, pessoa);
            await ctx.SaveChangesAsync(Ct);

            var api = ProjetoEntity.Criar(aplicacao.Id, ContextoDoCadastro.IdUnico(), "g/api", "api", Stack.Dotnet);
            var web = ProjetoEntity.Criar(aplicacao.Id, ContextoDoCadastro.IdUnico(), "g/web", "web", Stack.Dotnet);
            ctx.AddRange(api, web);
            if (sub is not null)
                ctx.Add(PapelAplicacaoEntity.Criar(aplicacao.Id, sub, PapelAplicacao.Membro));
            await ctx.SaveChangesAsync(Ct);

            return new App(aplicacao, pessoa, api, web);
        }

        // Entrega com um Fluxo por Projeto; `ajustar` roda depois de gravada (já com os ids) e é gravado em seguida.
        private async Task<EntregaEntity> EntregaAsync(
            App app, string nome = "Entrega", string fatia = "B2", Action<EntregaEntity>? ajustar = null)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            FluxoDaEntrega Fluxo(ProjetoEntity projeto) => new(projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega(fatia, true)]);
            var entrega = EntregaEntity.Abrir(app.Aplicacao, app.Pessoa, [Fluxo(app.Api), Fluxo(app.Web)], CenarioDeEntrega.T0, nome).Value;
            await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
            await ctx.SaveChangesAsync(Ct);

            if (ajustar is not null)
            {
                ajustar(entrega);
                await ctx.SaveChangesAsync(Ct);
            }

            return entrega;
        }

        private static void Situacao(EntregaEntity entrega, SituacaoEntrega situacao)
            => Definir(entrega, nameof(EntregaEntity.Situacao), situacao);

        // Uma Entrega de cada caso das abas. A `parcial` é Encerrada com só um Fluxo superado: continua concluída.
        private async Task<(Guid Aberta, Guid Concluida, Guid Parcial, Guid Cancelada, Guid Superada)> CasosDasAbasAsync(App app)
        {
            var aberta = await EntregaAsync(app);
            var porFluxo = aberta.Fluxos[0].Id;
            var concluida = await EntregaAsync(app, ajustar: e => Situacao(e, SituacaoEntrega.Encerrada));
            var parcial = await EntregaAsync(app, ajustar: e =>
            {
                e.Fluxos[0].Superar(porFluxo, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                Situacao(e, SituacaoEntrega.Encerrada);
            });
            var cancelada = await EntregaAsync(app, ajustar: e => Situacao(e, SituacaoEntrega.Cancelada));
            var superada = await EntregaAsync(app, ajustar: e =>
            {
                foreach (var fluxo in e.Fluxos)
                    fluxo.Superar(porFluxo, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                e.EncerrarSeSuperada().Should().BeTrue();
            });

            return (aberta.PublicId, concluida.PublicId, parcial.PublicId, cancelada.PublicId, superada.PublicId);
        }

        [Fact, DisplayName("Critério 6: cada grupo segue a regra das abas e o padrão é abertas")]
        public async Task Grupos()
        {
            var sub = Sub();
            var c = await CasosDasAbasAsync(await AplicacaoAsync(sub));
            var sessao = await SessaoAsync(sub);

            (await IdsAsync("", sessao)).Should().Equal(c.Aberta);
            (await IdsAsync("?grupo=abertas", sessao)).Should().Equal(c.Aberta);
            (await IdsAsync("?grupo=concluidas", sessao)).Should().BeEquivalentTo([c.Concluida, c.Parcial]);
            (await IdsAsync("?grupo=canceladas", sessao)).Should().BeEquivalentTo([c.Cancelada, c.Superada]);
            (await IdsAsync("?grupo=todas", sessao)).Should()
                .BeEquivalentTo([c.Aberta, c.Concluida, c.Parcial, c.Cancelada, c.Superada]);
        }

        [Fact, DisplayName("Critério 6: as contagens batem com o total de cada grupo")]
        public async Task Contagens()
        {
            var sub = Sub();
            await CasosDasAbasAsync(await AplicacaoAsync(sub));
            // Entrega de Aplicação alheia: não entra em contagem nenhuma.
            await EntregaAsync(await AplicacaoAsync(Sub()));

            (await ContagensAsync("", await SessaoAsync(sub))).Should().Be((1, 2, 2, 5));
        }

        [Theory, DisplayName("Critério 6: grupo desconhecido responde 400")]
        [InlineData("outro")]
        [InlineData("Abertas")]
        public async Task GrupoInvalido(string grupo)
        {
            var r = await GetAsync($"{Rota}?grupo={grupo}", await SessaoAsync(Sub()));

            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await ExcecoesHttp.CodigoAsync(r)).Should().Be("entrega.grupo-invalido");
        }

        [Fact, DisplayName("Critério 6: as contagens exigem sessão e as flags")]
        public async Task ContagensProtegidas()
        {
            var semSessao = await ExcecoesHttp.EnviarAsync(_api, HttpMethod.Get, Rota + "/contagens", null);
            semSessao.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            var ligada = await GetAsync(Rota + "/contagens", await SessaoAsync(Sub()));
            ligada.StatusCode.Should().Be(HttpStatusCode.OK);

            var desligada = _api.WithWebHostBuilder(b => b.UseSetting("Features:E1c", "false"));
            var sessao = await ExcecoesHttp.SessaoAsync(desligada, Sub(), "mor");
            var r = await ExcecoesHttp.EnviarAsync(desligada, HttpMethod.Get, Rota + "/contagens", sessao);
            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Theory, DisplayName("Critério 7: busca por nome, código de Fatia ou versão, sem diferenciar maiúsculas")]
        [InlineData("cobran", "nome")]
        [InlineData("COBRAN", "nome")]
        [InlineData("k7", "fatia")]
        [InlineData("12.34", "versao")]
        public async Task Busca(string busca, string esperada)
        {
            var sub = Sub();
            var app = await AplicacaoAsync(sub);
            var porNome = await EntregaAsync(app, nome: "Nova Cobrança");
            var porFatia = await EntregaAsync(app, fatia: "K7");
            var porVersao = await EntregaAsync(app,
                ajustar: e => Definir(e.Fluxos[1], nameof(FluxoEntity.Versao), "12.34.0"));
            var id = esperada == "nome" ? porNome.PublicId : esperada == "fatia" ? porFatia.PublicId : porVersao.PublicId;
            var sessao = await SessaoAsync(sub);

            (await IdsAsync($"?busca={busca}", sessao)).Should().Equal(id);
            (await ContagensAsync($"?busca={busca}", sessao)).Should().Be((1, 0, 0, 1));
        }

        [Theory, DisplayName("Critério 7: %, _ e a barra invertida são texto, não curinga")]
        [InlineData("%", "100% pronto")]
        [InlineData("_", "modulo_a")]
        [InlineData("\\", "pasta\\x")]
        public async Task CuringasSaoTexto(string busca, string nome)
        {
            var sub = Sub();
            var app = await AplicacaoAsync(sub);
            var alvo = await EntregaAsync(app, nome: nome);
            await EntregaAsync(app, nome: "sem nada especial");

            (await IdsAsync($"?busca={Uri.EscapeDataString(busca)}", await SessaoAsync(sub))).Should().Equal(alvo.PublicId);
        }

        [Theory, DisplayName("Critério 5: busca com caractere nulo é 400, na lista e nas contagens")]
        [InlineData("")]
        [InlineData("/contagens")]
        public async Task BuscaComCaractereNulo(string rota)
        {
            var r = await GetAsync($"{Rota}{rota}?busca=a%00b", await SessaoAsync(Sub()));

            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        [Fact, DisplayName("Critério 2: a busca não amplia o escopo por papel")]
        public async Task BuscaNaoAmpliaEscopo()
        {
            var sub = Sub();
            var nome = $"alvo-{Guid.NewGuid():N}";
            await EntregaAsync(await AplicacaoAsync(Sub()), nome: nome);
            var sessao = await SessaoAsync(sub);

            (await IdsAsync($"?grupo=todas&busca={nome}", sessao)).Should().BeEmpty();
            (await ContagensAsync($"?busca={nome}", sessao)).Should().Be((0, 0, 0, 0));
        }

        [Fact, DisplayName("Critério 2: aplicacaoId repetível filtra pelas Aplicações pedidas, também para o MOR")]
        public async Task FiltroDeAplicacao()
        {
            var sub = Sub();
            var (um, dois, tres) = (await AplicacaoAsync(sub), await AplicacaoAsync(sub), await AplicacaoAsync(sub));
            var (a, b) = (await EntregaAsync(um), await EntregaAsync(dois));
            await EntregaAsync(tres);
            var query = $"?aplicacaoId={um.Aplicacao.PublicId}&aplicacaoId={dois.Aplicacao.PublicId}";

            foreach (var sessao in new[] { await SessaoAsync(sub), await SessaoAsync(Sub(), "mor") })
            {
                (await IdsAsync(query, sessao)).Should().BeEquivalentTo([a.PublicId, b.PublicId]);
                (await ContagensAsync(query, sessao)).Should().Be((2, 0, 0, 2));
            }
        }

        [Fact, DisplayName("Critério 2: Aplicação sem papel ou inexistente dá lista vazia e contagens zero")]
        public async Task AplicacaoForaDoEscopo()
        {
            var sub = Sub();
            await EntregaAsync(await AplicacaoAsync(sub));
            var alheia = await AplicacaoAsync(Sub());
            await EntregaAsync(alheia);
            var sessao = await SessaoAsync(sub);

            foreach (var id in new[] { alheia.Aplicacao.PublicId, Guid.NewGuid() })
            {
                (await IdsAsync($"?grupo=todas&aplicacaoId={id}", sessao)).Should().BeEmpty();
                (await ContagensAsync($"?aplicacaoId={id}", sessao)).Should().Be((0, 0, 0, 0));
            }
        }

        [Fact, DisplayName("Critério 2: aplicacaoId que não é Guid responde 400, sem cair na lista sem filtro")]
        public async Task AplicacaoIdMalformado()
        {
            var r = await GetAsync(Rota + "?aplicacaoId=abc", await SessaoAsync(Sub()));

            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
    }
}
