using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Data.Analises;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Entregas;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b.3, critérios 12 e 13: leitura (grupos, escopo, busca, paginação X-*, detalhe) e corridas com barreira, PostgreSQL real.
    [Trait("Fatia", "E2b")]
    public sealed class ExcecoesConsultaHttpTests : IClassFixture<ApiDeTeste>
    {
        private readonly ExcecoesHttp _h;
        private readonly InfraestruturaFixture _infra;

        public ExcecoesConsultaHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _h = new ExcecoesHttp(infra);
            _h.Preparar(api);
        }

        private Task<HttpResponseMessage> Get(string sessao, string url, int? pagina = null, int? tamanho = null)
            => EnviarAsync(_h.Ligada, HttpMethod.Get, url, sessao, null, pagina, tamanho);

        private static async Task<string[]> TitulosAsync(HttpResponseMessage r)
            => (await JsonAsync(r)).AsArray().Select(x => x!["achadoTitulo"]!.GetValue<string>()).ToArray();

        // Aplicação com uma Exceção em cada grupo.
        private async Task<ExcecoesHttp.Cenario> SemeadoAsync()
        {
            var c = await _h.CriarAsync();
            await _h.SemearAsync(c, "f:pendente", EstadoExcecao.Pendente, titulo: "pendente-1");
            await _h.SemearAsync(c, "f:ativa", EstadoExcecao.Ativa, titulo: "ativa-1");
            await _h.SemearAsync(c, "f:vencendo", EstadoExcecao.Ativa, diasDeValidade: 5, titulo: "vencendo-1");
            await _h.SemearAsync(c, "f:vencida", EstadoExcecao.Ativa, diasDeValidade: -3, titulo: "vencida-1");
            await _h.SemearAsync(c, "f:reprovada", EstadoExcecao.Reprovada, titulo: "reprovada-1");
            await _h.SemearAsync(c, "f:cancelada", EstadoExcecao.Cancelada, titulo: "cancelada-1");
            await _h.SemearAsync(c, "f:revogada", EstadoExcecao.Revogada, titulo: "revogada-1");
            return c;
        }

        [Fact, DisplayName("13: cada grupo devolve só as suas Exceções (vencendo ≤ 14 dias e vencida derivadas) e as contagens batem com as abas")]
        public async Task Grupos()
        {
            var c = await SemeadoAsync();
            var sessao = await SessaoAsync(_h.Ligada, c.Membro);
            var chaves = new Dictionary<string, string[]>
            {
                ["pendentes"] = ["pendente-1"],
                ["ativas"] = ["ativa-1", "vencendo-1"],
                ["vencendo"] = ["vencendo-1"],
                ["vencidas"] = ["vencida-1"],
                ["encerradas"] = ["reprovada-1", "cancelada-1", "revogada-1"],
                ["todas"] = ["pendente-1", "ativa-1", "vencendo-1", "vencida-1", "reprovada-1", "cancelada-1", "revogada-1"]
            };

            foreach (var (grupo, esperados) in chaves)
            {
                var r = await Get(sessao, $"/api/v1/excecoes?grupo={grupo}");
                r.StatusCode.Should().Be(HttpStatusCode.OK, grupo);
                (await TitulosAsync(r)).Should().BeEquivalentTo(esperados, grupo);
            }

            var contagens = await JsonAsync(await Get(sessao, "/api/v1/excecoes/contagens"));
            (contagens["pendentes"]!.GetValue<int>(), contagens["ativas"]!.GetValue<int>(), contagens["vencendo"]!.GetValue<int>(),
                contagens["vencidas"]!.GetValue<int>(), contagens["encerradas"]!.GetValue<int>(), contagens["todas"]!.GetValue<int>())
                .Should().Be((1, 2, 1, 1, 3, 7));
        }

        [Fact, DisplayName("Excluída pela rota sai de todos os grupos e das contagens; o detalhe por id continua, como excluida")]
        public async Task ExcluidaNaoAparece()
        {
            var c = await _h.CriarAsync();
            var excecao = await _h.SemearAsync(c, "f:excluir", EstadoExcecao.Ativa, titulo: "vai-sair");
            var sessao = await SessaoAsync(_h.Ligada, c.Aprovador);

            var r = await EnviarAsync(_h.Ligada, HttpMethod.Post, $"/api/v1/excecoes/{excecao.PublicId}/excluir", sessao, new { motivo = "registrada por engano" });

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            (await TitulosAsync(await Get(sessao, "/api/v1/excecoes"))).Should().BeEmpty();
            (await JsonAsync(await Get(sessao, "/api/v1/excecoes/contagens")))["todas"]!.GetValue<int>().Should().Be(0);
            (await JsonAsync(await Get(sessao, $"/api/v1/excecoes/{excecao.PublicId}")))["estado"]!.GetValue<string>().Should().Be("excluida");
        }

        [Fact, DisplayName("13: ordena por validade; vencida e vencendo vêm marcadas e o estado gravado continua ativa")]
        public async Task OrdemEMarcas()
        {
            var c = await SemeadoAsync();

            var r = await Get(await SessaoAsync(_h.Ligada, c.Membro), "/api/v1/excecoes?grupo=ativas");
            var itens = (await JsonAsync(r)).AsArray();

            itens.Select(i => i!["achadoTitulo"]!.GetValue<string>()).Should().Equal("vencendo-1", "ativa-1");
            itens[0]!["vencendo"]!.GetValue<bool>().Should().BeTrue();
            itens[0]!["estado"]!.GetValue<string>().Should().Be("ativa");

            var vencida = (await JsonAsync(await Get(await SessaoAsync(_h.Ligada, c.Membro), "/api/v1/excecoes?grupo=vencidas"))).AsArray()[0]!;
            vencida["vencida"]!.GetValue<bool>().Should().BeTrue();
            vencida["estado"]!.GetValue<string>().Should().Be("ativa");
        }

        [Fact, DisplayName("13: escopo por papel: quem tem papel só em A não vê as de B; o MOR vê todas; filtro por Aplicação")]
        public async Task EscopoPorPapel()
        {
            var a = await _h.CriarAsync();
            var b = await _h.CriarAsync();
            await _h.SemearAsync(a, "f:a", titulo: "da-a");
            await _h.SemearAsync(b, "f:b", titulo: "da-b");

            var membro = await TitulosAsync(await Get(await SessaoAsync(_h.Ligada, a.Membro), "/api/v1/excecoes"));
            var semPapel = await TitulosAsync(await Get(await SessaoAsync(_h.Ligada, "sub-sem-papel"), "/api/v1/excecoes"));
            var mor = await SessaoAsync(_h.Ligada, "sub-mor", "mor");
            var morFiltrado = await TitulosAsync(await Get(mor, $"/api/v1/excecoes?aplicacaoId={b.AplicacaoId}&grupo=todas"));
            var membroNaDeOutra = await TitulosAsync(await Get(await SessaoAsync(_h.Ligada, a.Membro), $"/api/v1/excecoes?aplicacaoId={b.AplicacaoId}"));
            var morTodas = await TitulosAsync(await Get(mor, "/api/v1/excecoes", tamanho: 100));

            membro.Should().Equal("da-a");
            semPapel.Should().BeEmpty();
            morFiltrado.Should().Equal("da-b");
            membroNaDeOutra.Should().BeEmpty();
            morTodas.Should().Contain(["da-a", "da-b"]);
        }

        [Fact, DisplayName("13: busca por título, tipo de Achado e regra (sem diferenciar maiúsculas), com curinga escapado")]
        public async Task Busca()
        {
            var c = await _h.CriarAsync();
            await _h.SemearAsync(c, "opengrep:sqli", titulo: "Injeção de SQL raríssima");
            await _h.SemearAsync(c, "trivy:cve-1", titulo: "outro");
            var sessao = await SessaoAsync(_h.Ligada, c.Membro);

            (await TitulosAsync(await Get(sessao, "/api/v1/excecoes?busca=RARÍSSIMA"))).Should().Equal("Injeção de SQL raríssima");
            (await TitulosAsync(await Get(sessao, "/api/v1/excecoes?busca=trivy"))).Should().Equal("outro");
            (await TitulosAsync(await Get(sessao, "/api/v1/excecoes?busca=%25"))).Should().BeEmpty();
        }

        [Fact, DisplayName("13: paginação por X-Page/X-Page-Size, com X-Total-Count e X-Total-Pages; grupo inválido = 400")]
        public async Task Paginacao()
        {
            var c = await SemeadoAsync();
            var sessao = await SessaoAsync(_h.Ligada, c.Membro);

            var pagina2 = await Get(sessao, "/api/v1/excecoes?grupo=todas", pagina: 2, tamanho: 3);
            var invalido = await Get(sessao, "/api/v1/excecoes?grupo=abertas");

            pagina2.StatusCode.Should().Be(HttpStatusCode.OK);
            pagina2.Headers.GetValues("X-Total-Count").Should().Equal("7");
            pagina2.Headers.GetValues("X-Total-Pages").Should().Equal("3");
            pagina2.Headers.GetValues("X-Page").Should().Equal("2");
            pagina2.Headers.GetValues("X-Page-Size").Should().Equal("3");
            (await TitulosAsync(pagina2)).Should().HaveCount(3);
            invalido.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodigoAsync(invalido)).Should().Be("excecao.grupo-invalido");
        }

        [Fact, DisplayName("13: detalhe com papel na Aplicação do registro; de outra Aplicação e inexistente = o mesmo 404 excecao.nao-encontrada")]
        public async Task DetalheUniforme()
        {
            var a = await _h.CriarAsync();
            var b = await _h.CriarAsync();
            var daB = await _h.SemearAsync(b, "f:b", titulo: "da-b");
            var daA = await _h.SemearAsync(a, "f:a", titulo: "da-a");
            var sessaoA = await SessaoAsync(_h.Ligada, a.Membro);

            var ok = await Get(sessaoA, $"/api/v1/excecoes/{daA.PublicId}");
            var deOutra = await Get(sessaoA, $"/api/v1/excecoes/{daB.PublicId}");
            var inexistente = await Get(sessaoA, $"/api/v1/excecoes/{Guid.NewGuid()}");

            ok.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(ok))["achadoTitulo"]!.GetValue<string>().Should().Be("da-a");
            deOutra.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodigoAsync(deOutra)).Should().Be("excecao.nao-encontrada");
            (await deOutra.Content.ReadAsStringAsync(Ct)).Should().Be(await inexistente.Content.ReadAsStringAsync(Ct));
        }

        [Fact, DisplayName("Detalhe traz onde o Achado aparece (Entrega, Fluxo e Etapa), no máximo 20")]
        public async Task OndeAparece()
        {
            var e = await CenarioDeEntrega.CriarAsync(_infra, projetos: 22);
            var sub = $"sub-onde-{Guid.NewGuid():N}";
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(PapelAplicacaoEntity.Criar(e.Aplicacao.Id, sub, PapelAplicacao.Membro));
                foreach (var fluxo in e.Entrega.Fluxos)
                {
                    var analise = AnaliseEntity.Criar(fluxo.Id, AmbienteDeploy.Qa, EscopoAnalise.Deploy, "k8s-a", "opengrep", TipoAnalise.Ferramenta,
                        VereditoAnalise.Reprovado, null, 77, Agora.AddMinutes(-5), [new NovoAchado(SeveridadeAchado.Alta, "t", "rx", "src/a.cs", 7, null, "var x = 1;")]).Value;
                    await new AnaliseRepositorio(ctx).SubstituirAsync(fluxo.Id, AmbienteDeploy.Qa, EscopoAnalise.Deploy, 77, [analise], Ct);
                }
                await ctx.SaveChangesAsync(Ct);
            }
            var excecao = await SemearAvulsaAsync(e.Aplicacao.Id, "opengrep:rx");

            var r = await Get(await SessaoAsync(_h.Ligada, sub), $"/api/v1/excecoes/{excecao.PublicId}");

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var onde = (await JsonAsync(r))["ondeAparece"]!.AsArray();
            onde.Should().HaveCount(20);
            onde[0]!["etapa"]!.GetValue<string>().Should().Be("qa");
            onde[0]!["entregaId"]!.GetValue<Guid>().Should().Be(e.Entrega.PublicId);

            var locais = (await JsonAsync(await Get(await SessaoAsync(_h.Ligada, sub), $"/api/v1/excecoes/{excecao.PublicId}")))["locais"]!.AsArray();
            locais.Should().HaveCount(20);
            locais[0]!["arquivo"]!.GetValue<string>().Should().Be("src/a.cs");
            locais[0]!["linha"]!.GetValue<int>().Should().Be(7);
            locais[0]!["trecho"]!.GetValue<string>().Should().Be("var x = 1;");
            locais[0]!["projeto"]!.GetValue<string>().Should().NotBeEmpty();
        }

        private async Task<ExcecaoEntity> SemearAvulsaAsync(long aplicacaoId, string chave)
        {
            var e = ExcecaoEntity.Pedir(new NovoPedidoDeExcecao(aplicacaoId, chave, "t", "opengrep", "rx", SeveridadeAchado.Alta, TipoExcecao.RiscoAceito,
                [AmbienteDeploy.Qa], DateOnly.FromDateTime(DateTime.UtcNow).AddDays(30), new string('m', 20), null, null, null), new PessoaDaExcecao("sub-ana", "Ana"), Agora).Value;
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(e);
            await ctx.SaveChangesAsync(Ct);
            return e;
        }

        [Fact, DisplayName("12: dois pedidos simultâneos do mesmo tipo (barreira): um 201 e outro 409 excecao.pedido-pendente-existe, nunca 500")]
        public async Task DoisPedidosSimultaneos()
        {
            var c = await _h.CriarAsync((SeveridadeAchado.Alta, "r1"));
            var sessaoA = await SessaoAsync(_h.Ligada, c.Membro);
            var sessaoB = await SessaoAsync(_h.Ligada, c.Aprovador);
            using var barreira = new Barrier(2);

            Task<HttpResponseMessage> Pedir(string sessao) => Task.Run(async () =>
            {
                barreira.SignalAndWait(TimeSpan.FromSeconds(30));
                return await EnviarAsync(_h.Ligada, HttpMethod.Post, "/api/v1/excecoes", sessao, Pedido(c.AplicacaoId, "opengrep:r1"));
            });

            var respostas = await Task.WhenAll(Pedir(sessaoA), Pedir(sessaoB));

            respostas.Select(r => (int)r.StatusCode).Order().Should().Equal(201, 409);
            var perdedora = respostas.Single(r => r.StatusCode == HttpStatusCode.Conflict);
            (await CodigoAsync(perdedora)).Should().Be("excecao.pedido-pendente-existe");
        }

        [Fact, DisplayName("12: duas decisões simultâneas na mesma Exceção (barreira): uma vence (200) e a outra recebe 409 excecao.estado-invalido, nunca 500")]
        public async Task DuasDecisoesSimultaneas()
        {
            var c = await _h.CriarAsync();
            var pendente = await _h.SemearAsync(c, "f:corrida");
            var aprovador = await SessaoAsync(_h.Ligada, c.Aprovador);
            var outro = await SessaoAsync(_h.Ligada, c.Aprovador, "mor");
            using var barreira = new Barrier(2);

            Task<HttpResponseMessage> Decidir(string sessao, string acao, object corpo) => Task.Run(async () =>
            {
                barreira.SignalAndWait(TimeSpan.FromSeconds(30));
                return await EnviarAsync(_h.Ligada, HttpMethod.Post, $"/api/v1/excecoes/{pendente.PublicId}/{acao}", sessao, corpo);
            });

            var respostas = await Task.WhenAll(
                Decidir(aprovador, "aprovar", new { }),
                Decidir(outro, "reprovar", new { motivo = "reprovada na corrida, motivo longo" }));

            respostas.Select(r => (int)r.StatusCode).Order().Should().Equal(200, 409);
            (await CodigoAsync(respostas.Single(r => r.StatusCode == HttpStatusCode.Conflict))).Should().Be("excecao.estado-invalido");
        }
    }
}
