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
    // E2b.4, critérios 9 e 10 (spec 04-excecoes.md, rota do lote): host de teste com sessão falsa, PostgreSQL real.
    [Trait("Fatia", "E2b")]
    public sealed class ExcecoesEmLoteHttpTests : IClassFixture<ApiDeTeste>
    {
        private readonly ExcecoesHttp _h;
        private readonly InfraestruturaFixture _infra;

        public ExcecoesEmLoteHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _h = new ExcecoesHttp(infra);
            _h.Preparar(api);
        }

        private static readonly (SeveridadeAchado, string) R1 = (SeveridadeAchado.Alta, "r1");
        private static readonly (SeveridadeAchado, string) R2 = (SeveridadeAchado.Critica, "r2");
        private const string Ordem = "Diretoria de Operações";

        private static string Url(ExcecoesHttp.Cenario c, string etapa = "qa")
            => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/etapas/{etapa}/excecoes-em-lote";

        private static object Corpo(int dias = 30, string? ordenadoPor = Ordem, string? motivo = Motivo)
            => new { ordenadoPor, motivo, validaAte = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(dias).ToString("yyyy-MM-dd") };

        private Task<HttpResponseMessage> Lote(string sessao, ExcecoesHttp.Cenario c, object? corpo = null, string etapa = "qa", bool ligada = true)
            => EnviarAsync(ligada ? _h.Ligada : _h.Desligada, HttpMethod.Post, Url(c, etapa), sessao, corpo ?? Corpo());

        private async Task<List<ExcecaoEntity>> ExcecoesAsync(ExcecoesHttp.Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<ExcecaoEntity>().AsNoTracking().Where(e => e.AplicacaoId == c.Id).OrderBy(e => e.Id).ToListAsync(Ct);
        }

        [Fact, DisplayName("9: Publicador aceita o lote: 200 com criadas, jaCobertas e etapaLiberada; Exceções ativas de lote; Etapa volta a aguardando-aprovacao; Auditoria por Exceção; log sem texto")]
        public async Task CaminhoFeliz()
        {
            var c = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(c, 4242, R1, R2);
            var sessao = await SessaoAsync(_h.Ligada, c.Publicador);

            var r = await Lote(sessao, c);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var j = await JsonAsync(r);
            (j["criadas"]!.GetValue<int>(), j["jaCobertas"]!.GetValue<int>(), j["etapaLiberada"]!.GetValue<bool>()).Should().Be((2, 0, true));
            (await _h.EtapaQaAsync(c)).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);

            var excecoes = await ExcecoesAsync(c);
            excecoes.Should().HaveCount(2).And.OnlyContain(e =>
                e.Estado == EstadoExcecao.Ativa && e.Origem == OrigemExcecao.Lote && e.Tipo == TipoExcecao.RiscoAceito && e.OrdenadaPor == Ordem
                && e.Motivo == Motivo && e.DecididaPorSub == c.Publicador && e.PedidaPorSub == c.Publicador && !e.Autoaprovacao
                && e.Ambientes.SequenceEqual(new[] { AmbienteDeploy.Qa }));
            excecoes.Select(e => e.ChaveDoTipo).Should().BeEquivalentTo(["opengrep:r1", "opengrep:r2"]);

            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var audit = await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking()
                .Where(a => a.AplicacaoId == c.Id && a.Entidade == "Excecao").ToListAsync(Ct);
            audit.Should().HaveCount(2).And.OnlyContain(a => a.Categoria == CategoriaAuditoria.Excecao && a.Acao == AcaoAuditoria.Criou
                && a.Usuario == c.Publicador && a.Depois!.Contains(Ordem) && a.Depois.Contains("lote"));

            var log = _h.Ligada.Services.GetRequiredService<LogDeTeste>().Eventos
                .Select(e => e.RenderMessage() + string.Concat(e.Properties.Values.Select(v => v.ToString())) + e.Exception).ToList();
            log.Should().NotContain(l => l.Contains("alert(") || l.Contains("com marcação") || l.Contains(Ordem));
        }

        [Fact, DisplayName("9: MOR aceita; já coberto (Exceção vigente de outro pedido) entra em jaCobertas e não duplica; repetir o lote é idempotente")]
        public async Task JaCobertasEIdempotencia()
        {
            var c = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(c, 4242, R1, R2);
            await _h.SemearAsync(c, "opengrep:r1", EstadoExcecao.Ativa);
            var mor = await SessaoAsync(_h.Ligada, "sub-mor", "mor");

            var primeiro = await JsonAsync(await Lote(mor, c));
            var segundo = await Lote(mor, c);

            (primeiro["criadas"]!.GetValue<int>(), primeiro["jaCobertas"]!.GetValue<int>(), primeiro["etapaLiberada"]!.GetValue<bool>()).Should().Be((1, 1, true));
            segundo.StatusCode.Should().Be(HttpStatusCode.Conflict); // a Etapa já foi liberada: não está mais bloqueada
            (await ExcecoesAsync(c)).Should().HaveCount(2);
        }

        [Fact, DisplayName("9: Etapa bloqueada por gate.bloqueado: o lote cria as Exceções mas etapaLiberada é false (a reexecução é que libera)")]
        public async Task GateBloqueadoNaoLibera()
        {
            var c = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(c, 4242, R1);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var etapa = await ctx.Set<EtapaFluxoEntity>().SingleAsync(e => e.FluxoId == c.Pipeline.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct);
                typeof(EtapaFluxoEntity).GetProperty(nameof(EtapaFluxoEntity.CodigoFalha))!.SetValue(etapa, "gate.bloqueado");
                await ctx.SaveChangesAsync(Ct);
            }

            var r = await Lote(await SessaoAsync(_h.Ligada, c.Publicador), c);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var j = await JsonAsync(r);
            (j["criadas"]!.GetValue<int>(), j["etapaLiberada"]!.GetValue<bool>()).Should().Be((1, false));
            (await _h.EtapaQaAsync(c)).Estado.Should().Be(EstadoEtapa.Bloqueada);
        }

        [Fact, DisplayName("10: Features:E2b desligada = 404 na rota do lote")]
        public async Task FlagDesligada()
        {
            var c = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(c, 4242, R1);

            var r = await Lote(await SessaoAsync(_h.Desligada, c.Publicador), c, ligada: false);

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ExcecoesAsync(c)).Should().BeEmpty();
        }

        [Fact, DisplayName("10: sem sessão = 401")]
        public async Task SemSessao()
        {
            var c = await _h.CriarAsync();

            (await Lote(null!, c)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact, DisplayName("10: Membro e Aprovador técnico = 403 excecao.sem-permissao; sem papel = 404 igual a Entrega inexistente; nada é criado")]
        public async Task Permissao()
        {
            var c = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(c, 4242, R1, R2);

            var membro = await Lote(await SessaoAsync(_h.Ligada, c.Membro), c);
            var aprovador = await Lote(await SessaoAsync(_h.Ligada, c.Aprovador), c);
            var estranho = await Lote(await SessaoAsync(_h.Ligada, "sub-estranho"), c);
            var inexistente = await EnviarAsync(_h.Ligada, HttpMethod.Post,
                $"/api/v1/entregas/{Guid.NewGuid()}/fluxos/{Guid.NewGuid()}/etapas/qa/excecoes-em-lote", await SessaoAsync(_h.Ligada, "sub-estranho"), Corpo());

            foreach (var r in new[] { membro, aprovador })
            {
                r.StatusCode.Should().Be(HttpStatusCode.Forbidden);
                (await CodigoAsync(r)).Should().Be("excecao.sem-permissao");
            }
            estranho.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await CodigoAsync(estranho)).Should().Be("entrega.nao-encontrada");
            (await estranho.Content.ReadAsStringAsync(Ct)).Should().Be(await inexistente.Content.ReadAsStringAsync(Ct));
            (await ExcecoesAsync(c)).Should().BeEmpty();
            (await _h.EtapaQaAsync(c)).Estado.Should().Be(EstadoEtapa.Bloqueada);
        }

        [Fact, DisplayName("10: Etapa fora de qa/hml/prd = 404; Etapa que não está bloqueada = 409 excecao.etapa-nao-bloqueada; nada é criado")]
        public async Task EtapaInvalida()
        {
            var c = await _h.CriarAsync(R1);
            var sessao = await SessaoAsync(_h.Ligada, c.Publicador);

            var abertura = await Lote(sessao, c, etapa: "abertura");
            var naoBloqueada = await Lote(sessao, c);

            abertura.StatusCode.Should().Be(HttpStatusCode.NotFound);
            naoBloqueada.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(naoBloqueada)).Should().Be("excecao.etapa-nao-bloqueada");
            (await ExcecoesAsync(c)).Should().BeEmpty();
        }

        [Fact, DisplayName("10: sem Achado bloqueante = 422 excecao.lote-sem-bloqueantes; mais de 200 tipos = 422 excecao.lote-grande-demais; nada é criado")]
        public async Task LoteSemBloqueantesEGrandeDemais()
        {
            var sem = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(sem, 4242, (SeveridadeAchado.Media, "m1"), (SeveridadeAchado.Baixa, "b1"));
            var grande = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(grande, 4242, Enumerable.Range(0, 201).Select(i => (SeveridadeAchado.Alta, $"r{i}")).ToArray());

            var rSem = await Lote(await SessaoAsync(_h.Ligada, sem.Publicador), sem);
            var rGrande = await Lote(await SessaoAsync(_h.Ligada, grande.Publicador), grande);

            rSem.StatusCode.Should().Be((HttpStatusCode)422);
            (await CodigoAsync(rSem)).Should().Be("excecao.lote-sem-bloqueantes");
            rGrande.StatusCode.Should().Be((HttpStatusCode)422);
            (await CodigoAsync(rGrande)).Should().Be("excecao.lote-grande-demais");
            (await ExcecoesAsync(sem)).Should().BeEmpty();
            (await ExcecoesAsync(grande)).Should().BeEmpty();
        }

        [Fact, DisplayName("10: prazo acima de 90 dias, passado, sem ordenadoPor, ordenadoPor com mais de 200 e motivo curto = 422 excecao.corpo-invalido; nada é criado")]
        public async Task CorpoInvalido()
        {
            var c = await _h.CriarAsync();
            await _h.BloquearEtapaQaAsync(c, 4242, R1);
            var sessao = await SessaoAsync(_h.Ligada, c.Publicador);

            foreach (var corpo in new[]
            {
                Corpo(dias: 91), Corpo(dias: 0), Corpo(ordenadoPor: null), Corpo(ordenadoPor: new string('o', 201)), Corpo(motivo: "curto"), Corpo(motivo: null),
                (object)new { ordenadoPor = Ordem, motivo = Motivo }
            })
            {
                var r = await Lote(sessao, c, corpo);
                r.StatusCode.Should().Be((HttpStatusCode)422);
                (await CodigoAsync(r)).Should().Be("excecao.corpo-invalido");
            }
            (await ExcecoesAsync(c)).Should().BeEmpty();
            (await _h.EtapaQaAsync(c)).Estado.Should().Be(EstadoEtapa.Bloqueada);
        }
    }
}
