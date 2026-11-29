using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Excecoes
{
    // E2b.3 (spec 04-excecoes.md, rotas): host de teste com sessão falsa, PostgreSQL real. Critérios 12 a 16.
    [Trait("Fatia", "E2b")]
    public sealed class ExcecoesHttpTests : IClassFixture<ApiDeTeste>
    {
        private readonly ExcecoesHttp _h;
        private readonly InfraestruturaFixture _infra;

        public ExcecoesHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _h = new ExcecoesHttp(infra);
            _h.Preparar(api);
        }

        private static readonly (SeveridadeAchado, string) R1 = (SeveridadeAchado.Alta, "r1");
        private static readonly (SeveridadeAchado, string) R2 = (SeveridadeAchado.Critica, "r2");

        private Task<HttpResponseMessage> Post(string sessao, string url, object? corpo = null)
            => EnviarAsync(_h.Ligada, HttpMethod.Post, url, sessao, corpo ?? new { });

        private Task<HttpResponseMessage> Get(string sessao, string url, int? pagina = null, int? tamanho = null)
            => EnviarAsync(_h.Ligada, HttpMethod.Get, url, sessao, null, pagina, tamanho);

        [Fact, DisplayName("13: Features:E2b desligada = 404 só nas rotas novas; o /permissoes (A1) segue 200 com as três permissões novas")]
        public async Task FlagDesligada()
        {
            var c = await _h.CriarAsync(R1);
            var sessao = await SessaoAsync(_h.Desligada, c.Membro);
            var id = Guid.NewGuid();

            var respostas = new[]
            {
                await EnviarAsync(_h.Desligada, HttpMethod.Post, "/api/v1/excecoes", sessao, Pedido(c.AplicacaoId, "opengrep:r1")),
                await EnviarAsync(_h.Desligada, HttpMethod.Get, "/api/v1/excecoes", sessao),
                await EnviarAsync(_h.Desligada, HttpMethod.Get, "/api/v1/excecoes/contagens", sessao),
                await EnviarAsync(_h.Desligada, HttpMethod.Get, $"/api/v1/excecoes/{id}", sessao),
                await EnviarAsync(_h.Desligada, HttpMethod.Post, $"/api/v1/excecoes/{id}/aprovar", sessao, new { }),
                await EnviarAsync(_h.Desligada, HttpMethod.Post, $"/api/v1/excecoes/{id}/cancelar", sessao, new { })
            };
            var permissoes = await EnviarAsync(_h.Desligada, HttpMethod.Get, $"/api/v1/aplicacoes/{c.AplicacaoId}/permissoes", sessao);

            respostas.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.NotFound);
            permissoes.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(permissoes))["podePedirExcecao"]!.GetValue<bool>().Should().BeTrue();
        }

        [Fact, DisplayName("Rotas nunca anônimas: sem sessão 401")]
        public async Task SemSessao()
        {
            var r = await EnviarAsync(_h.Ligada, HttpMethod.Get, "/api/v1/excecoes", null);
            var p = await EnviarAsync(_h.Ligada, HttpMethod.Post, "/api/v1/excecoes", null, new { });

            r.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            p.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact, DisplayName("/permissoes devolve podePedirExcecao, podeDecidirExcecao e podeAceitarExcecaoEmLote pelas regras das rotas")]
        public async Task Permissoes()
        {
            var c = await _h.CriarAsync(R1);

            async Task<(bool, bool, bool)> De(string sub, params string[] perfis)
            {
                var r = await Get(await SessaoAsync(_h.Ligada, sub, perfis), $"/api/v1/aplicacoes/{c.AplicacaoId}/permissoes");
                var j = await JsonAsync(r);
                return (j["podePedirExcecao"]!.GetValue<bool>(), j["podeDecidirExcecao"]!.GetValue<bool>(), j["podeAceitarExcecaoEmLote"]!.GetValue<bool>());
            }

            (await De(c.Membro)).Should().Be((true, false, false));
            (await De(c.Aprovador)).Should().Be((true, true, false));
            (await De(c.Publicador)).Should().Be((true, false, true));
            (await De("sub-mor", "mor")).Should().Be((true, true, true));
        }

        [Fact, DisplayName("16: pedir devolve 201 com o Achado do servidor, motivo e título como texto puro, e o log não leva motivo nem título")]
        public async Task PedirTextoPuroELog()
        {
            var c = await _h.CriarAsync(R1);
            var sessao = await SessaoAsync(_h.Ligada, c.Membro);

            var r = await Post(sessao, "/api/v1/excecoes", Pedido(c.AplicacaoId, "opengrep:r1"));

            r.StatusCode.Should().Be(HttpStatusCode.Created);
            var j = await JsonAsync(r);
            j["estado"]!.GetValue<string>().Should().Be("pendente");
            j["achadoTitulo"]!.GetValue<string>().Should().Be(Titulo);
            j["achadoSeveridade"]!.GetValue<string>().Should().Be("alta");
            j["achadoFonte"]!.GetValue<string>().Should().Be("opengrep");
            j["motivo"]!.GetValue<string>().Should().Be(Motivo);
            j["aplicacaoId"]!.GetValue<Guid>().Should().Be(c.AplicacaoId);
            j["pedidaPorNome"]!.GetValue<string>().Should().Be("Dev Teste");
            var log = _h.Ligada.Services.GetRequiredService<LogDeTeste>().Eventos
                .Select(e => e.RenderMessage() + string.Concat(e.Properties.Values.Select(v => v.ToString())) + e.Exception).ToList();
            log.Should().NotContain(l => l.Contains("alert(") || l.Contains("com marcação") || l.Contains("esteira_session"));
        }

        [Fact, DisplayName("Pedir: Achado que a Esteira não recebeu = 422; sem papel e Aplicação inexistente = o mesmo 404; corpo inválido = 422")]
        public async Task PedirErros()
        {
            var c = await _h.CriarAsync(R1);
            var sessao = await SessaoAsync(_h.Ligada, c.Membro);
            var estranho = await SessaoAsync(_h.Ligada, "sub-sem-papel");

            var desconhecido = await Post(sessao, "/api/v1/excecoes", Pedido(c.AplicacaoId, "opengrep:inventada"));
            var semPapel = await Post(estranho, "/api/v1/excecoes", Pedido(c.AplicacaoId, "opengrep:r1"));
            var inexistente = await Post(sessao, "/api/v1/excecoes", Pedido(Guid.NewGuid(), "opengrep:r1"));
            var prazo = await Post(sessao, "/api/v1/excecoes", Pedido(c.AplicacaoId, "opengrep:r1", dias: 91));
            var ambiente = await Post(sessao, "/api/v1/excecoes", Pedido(c.AplicacaoId, "opengrep:r1", ambientes: ["review"]));

            desconhecido.StatusCode.Should().Be((HttpStatusCode)422);
            (await CodigoAsync(desconhecido)).Should().Be("excecao.achado-desconhecido");
            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            inexistente.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await semPapel.Content.ReadAsStringAsync(Ct)).Should().Be(await inexistente.Content.ReadAsStringAsync(Ct));
            prazo.StatusCode.Should().Be((HttpStatusCode)422);
            (await CodigoAsync(prazo)).Should().Be("excecao.corpo-invalido");
            ambiente.StatusCode.Should().Be((HttpStatusCode)422);
            (await CodigoAsync(ambiente)).Should().Be("excecao.corpo-invalido");
        }

        [Fact, DisplayName("Pedir Exceção de Achado de OUTRA Aplicação (aplicacaoId do corpo trocado) = 422 achado-desconhecido ou 404, nunca grava")]
        public async Task AplicacaoDoCorpoConferida()
        {
            var a = await _h.CriarAsync(R1);
            var b = await _h.CriarAsync((SeveridadeAchado.Alta, "so-da-b"));
            var sessaoA = await SessaoAsync(_h.Ligada, a.Membro);

            var trocado = await Post(sessaoA, "/api/v1/excecoes", Pedido(b.AplicacaoId, "opengrep:so-da-b"));
            var chaveDeOutra = await Post(sessaoA, "/api/v1/excecoes", Pedido(a.AplicacaoId, "opengrep:so-da-b"));

            trocado.StatusCode.Should().Be(HttpStatusCode.NotFound);
            chaveDeOutra.StatusCode.Should().Be((HttpStatusCode)422);
        }

        [Fact, DisplayName("Decidir: Membro 403 sem-permissao; sem papel na Aplicação do REGISTRO e inexistente = o mesmo 404; quem pediu (Aprovador) 403 autoaprovacao; MOR autoaprova com motivo")]
        public async Task AutorizacaoNoServidor()
        {
            var c = await _h.CriarAsync(R1);
            var pedida = await _h.SemearAsync(c, "opengrep:r1", pedidaPor: c.Aprovador);
            var url = $"/api/v1/excecoes/{pedida.PublicId}";

            var membro = await Post(await SessaoAsync(_h.Ligada, c.Membro), $"{url}/aprovar");
            var estranho = await Post(await SessaoAsync(_h.Ligada, "sub-estranho"), $"{url}/aprovar");
            var inexistente = await Post(await SessaoAsync(_h.Ligada, "sub-estranho"), $"/api/v1/excecoes/{Guid.NewGuid()}/aprovar");
            var propria = await Post(await SessaoAsync(_h.Ligada, c.Aprovador), $"{url}/aprovar");
            var morSemMotivo = await Post(await SessaoAsync(_h.Ligada, c.Aprovador, "mor"), $"{url}/aprovar");
            var mor = await Post(await SessaoAsync(_h.Ligada, c.Aprovador, "mor"), $"{url}/aprovar", new { motivo = "autoaprovação do mor, urgente" });

            membro.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoAsync(membro)).Should().Be("excecao.sem-permissao");
            estranho.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodigoAsync(estranho)).Should().Be("excecao.nao-encontrada");
            (await estranho.Content.ReadAsStringAsync(Ct)).Should().Be(await inexistente.Content.ReadAsStringAsync(Ct));
            propria.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoAsync(propria)).Should().Be("excecao.autoaprovacao-nao-permitida");
            morSemMotivo.StatusCode.Should().Be((HttpStatusCode)422);
            mor.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(mor))["autoaprovacao"]!.GetValue<bool>().Should().BeTrue();
        }

        [Fact, DisplayName("Cancelar: só quem pediu; outra pessoa 403; depois de cancelada, aprovar = 409 estado-invalido")]
        public async Task Cancelar()
        {
            var c = await _h.CriarAsync(R1);
            var pedida = await _h.SemearAsync(c, "opengrep:r1", pedidaPor: c.Membro);
            var url = $"/api/v1/excecoes/{pedida.PublicId}";

            var outra = await Post(await SessaoAsync(_h.Ligada, c.Publicador), $"{url}/cancelar");
            var autor = await Post(await SessaoAsync(_h.Ligada, c.Membro), $"{url}/cancelar");
            var aprovar = await Post(await SessaoAsync(_h.Ligada, c.Aprovador), $"{url}/aprovar");

            outra.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoAsync(outra)).Should().Be("excecao.sem-permissao");
            autor.StatusCode.Should().Be(HttpStatusCode.OK);
            (await JsonAsync(autor))["estado"]!.GetValue<string>().Should().Be("cancelada");
            aprovar.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(aprovar)).Should().Be("excecao.estado-invalido");
        }

        [Fact, DisplayName("6, 8, 14, 15: pedir -> aprovar libera a Etapa bloqueada pelo resultado; Achado volta coberto com excecaoId; Auditoria Excecao por transição")]
        public async Task CaminhoFeliz()
        {
            var c = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(c, 4242, R1, R2);
            var membro = await SessaoAsync(_h.Ligada, c.Membro);
            var aprovador = await SessaoAsync(_h.Ligada, c.Aprovador);

            var ids = new List<Guid>();
            foreach (var chave in new[] { "opengrep:r1", "opengrep:r2" })
            {
                var pedido = await Post(membro, "/api/v1/excecoes", Pedido(c.AplicacaoId, chave));
                pedido.StatusCode.Should().Be(HttpStatusCode.Created);
                var id = (await JsonAsync(pedido))["id"]!.GetValue<Guid>();
                (await _h.EtapaQaAsync(c)).Estado.Should().Be(EstadoEtapa.Bloqueada);
                var aprovada = await Post(aprovador, $"/api/v1/excecoes/{id}/aprovar");
                aprovada.StatusCode.Should().Be(HttpStatusCode.OK);
                (await JsonAsync(aprovada))["estado"]!.GetValue<string>().Should().Be("ativa");
                ids.Add(id);
            }

            (await _h.EtapaQaAsync(c)).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);

            var analiseId = await AnaliseIdAsync(c);
            var achados = await Get(membro, $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/analises/{analiseId}/achados");
            achados.StatusCode.Should().Be(HttpStatusCode.OK);
            var lista = (await JsonAsync(achados)).AsArray();
            lista.Should().HaveCount(2).And.OnlyContain(a => a!["coberto"]!.GetValue<bool>());
            lista.Select(a => a!["excecaoId"]!.GetValue<Guid>()).Should().BeEquivalentTo(ids);
            lista.Select(a => a!["chaveDoTipo"]!.GetValue<string>()).Should().BeEquivalentTo(["opengrep:r1", "opengrep:r2"]);

            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var audit = await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking()
                .Where(a => a.AplicacaoId == c.Id && a.Entidade == "Excecao").OrderBy(a => a.Id).ToListAsync(Ct);
            audit.Should().HaveCount(4).And.OnlyContain(a => a.Categoria == CategoriaAuditoria.Excecao);
            audit.Select(a => a.Acao).Should().Equal(AcaoAuditoria.Criou, AcaoAuditoria.Alterou, AcaoAuditoria.Criou, AcaoAuditoria.Alterou);
            audit[0].Usuario.Should().Be(c.Membro);
            audit[0].Motivo.Should().Be(Motivo);
            audit[1].Usuario.Should().Be(c.Aprovador);
            audit[1].Antes.Should().Contain("pendente");
            audit[1].Depois.Should().Contain("ativa");
        }


        private async Task<Guid> AnaliseIdAsync(ExcecoesHttp.Cenario c)
        {
            var r = await Get(await SessaoAsync(_h.Ligada, c.Membro), $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/etapas/qa/analises");
            return (await JsonAsync(r))["analises"]![0]!["id"]!.GetValue<Guid>();
        }
    }
}
