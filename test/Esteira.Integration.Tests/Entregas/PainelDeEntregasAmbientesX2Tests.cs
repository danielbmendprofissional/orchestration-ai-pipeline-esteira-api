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
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // X2.3, critério 12: a grade de Ambientes por Projeto (QA, HML e PRD), com PostgreSQL real e sessão simulada.
    [Trait("Fatia", "X2")]
    public sealed class PainelDeEntregasAmbientesX2Tests : IClassFixture<ApiDeTeste>, IAsyncDisposable
    {
        private const string Rota = "/api/v1/entregas/painel";

        private const string Prefixo = "X2-Ambientes";

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;

        public PainelDeEntregasAmbientesX2Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:X2", "true");
                b.UseSetting("Features:E1c", "true");
                b.UseSetting("Features:E1b", "true");
            });
        }

        private async Task<JsonObject> PainelAsync(CenarioDoPainelX2 c, string consulta = "")
        {
            var r = await ExcecoesHttp.EnviarAsync(_api, HttpMethod.Get, Rota + consulta, await ExcecoesHttp.SessaoAsync(_api, c.Sub, []));
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await ExcecoesHttp.JsonAsync(r)).AsObject();
        }

        private static JsonNode Linha(JsonObject painel, string nomeDoProjeto)
            => painel["ambientes"]!.AsArray().Single(a => a!["projeto"]!["nome"]!.GetValue<string>() == nomeDoProjeto)!;

        private static string Estado(JsonNode linha, string ambiente) => linha[ambiente]!["estado"]!.GetValue<string>();

        [Fact, DisplayName("Critério 12: Projeto sem ocupação vem livre nos três Ambientes, com Projeto e Aplicação no item")]
        public async Task TudoLivre()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo, nome: "Aplicação Livre");
            var projeto = await c.NovoProjetoAsync("livre-api");

            var linha = Linha(await PainelAsync(c), "livre-api");

            linha["projeto"]!["id"]!.GetValue<Guid>().Should().Be(projeto.PublicId);
            linha["aplicacao"]!["id"]!.GetValue<Guid>().Should().Be(c.Aplicacao.PublicId);
            linha["aplicacao"]!["nome"]!.GetValue<string>().Should().Be(c.Aplicacao.Nome);
            foreach (var ambiente in new[] { "qa", "hml", "prd" })
            {
                Estado(linha, ambiente).Should().Be("livre");
                linha[ambiente]!.AsObject().ContainsKey("entregaId").Should().BeFalse();
                linha[ambiente]!.AsObject().ContainsKey("versao").Should().BeFalse();
            }
        }

        [Fact, DisplayName("Critério 12: hml e prd ocupados mostram a Entrega; prd livre traz a versão publicada mais recente do Projeto")]
        public async Task OcupadoEVersaoNoPrdLivre()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var ocupado = await c.NovoProjetoAsync("ocupado-api");
            var publicado = await c.NovoProjetoAsync("publicado-api");
            var agora = DateTime.UtcNow;

            var (entrega, fluxo) = await c.NovaEntregaAsync("Entrega no HML", agora, ocupado);
            await c.EtapaAsync(fluxo, "hml", "executando", agora);
            await c.OcuparAsync(ocupado, AmbienteDeploy.Hml, fluxo);
            await c.OcuparAsync(ocupado, AmbienteDeploy.Producao, fluxo);

            var (_, antigo) = await c.NovaEntregaAsync("Publicada antes", agora.AddDays(-10), publicado);
            await c.EtapaAsync(antigo, "prd", "concluido", agora.AddDays(-9));
            await c.VersaoAsync(antigo, "1.1.0");
            var (_, recente) = await c.NovaEntregaAsync("Publicada depois", agora.AddDays(-5), publicado);
            await c.EtapaAsync(recente, "prd", "concluido", agora.AddDays(-4));
            await c.VersaoAsync(recente, "1.2.0");
            var (_, superada) = await c.NovaEntregaAsync("Publicada e superada", agora.AddDays(-2), publicado);
            await c.EtapaAsync(superada, "prd", "concluido", agora.AddDays(-1));
            await c.VersaoAsync(superada, "9.9.9");
            await c.SuperarAsync(superada);

            var painel = await PainelAsync(c);
            var o = Linha(painel, "ocupado-api");
            var p = Linha(painel, "publicado-api");

            Estado(o, "hml").Should().Be("ocupado");
            o["hml"]!["entregaId"]!.GetValue<Guid>().Should().Be(entrega);
            o["hml"]!["entregaNome"]!.GetValue<string>().Should().Be("Entrega no HML");
            Estado(o, "prd").Should().Be("ocupado");
            o["prd"]!.AsObject().ContainsKey("versao").Should().BeFalse();
            Estado(p, "prd").Should().Be("livre");
            p["prd"]!["versao"]!.GetValue<string>().Should().Be("1.2.0");
            Estado(p, "hml").Should().Be("livre");
        }

        [Fact, DisplayName("Critério 12: Ambiente ocupado por Fluxo com a Etapa Bloqueada ou Falhou vem bloqueado")]
        public async Task Bloqueado()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync("bloqueado-api");
            var agora = DateTime.UtcNow;
            var (entrega, fluxo) = await c.NovaEntregaAsync("Entrega com falha", agora, projeto);
            await c.EtapaAsync(fluxo, "hml", "falhou", agora, "pipeline.falhou");
            await c.OcuparAsync(projeto, AmbienteDeploy.Hml, fluxo);

            var hml = Linha(await PainelAsync(c), "bloqueado-api")["hml"]!;

            hml["estado"]!.GetValue<string>().Should().Be("bloqueado");
            hml["entregaId"]!.GetValue<Guid>().Should().Be(entrega);
        }

        [Fact, DisplayName("ADR-0023: HML desligado no Projeto não vai na resposta")]
        public async Task SemHml()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync("sem-hml-api");
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Hml, habilitado: false).Value);
                await ctx.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            var linha = Linha(await PainelAsync(c), "sem-hml-api").AsObject();

            linha.ContainsKey("hml").Should().BeFalse();
            linha.ContainsKey("prd").Should().BeTrue();
        }

        [Fact, DisplayName("Critério 12: Ambiente ocupado com outro Fluxo esperando na fila vem em-fila, com a Entrega que o ocupa")]
        public async Task EmFila()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var projeto = await c.NovoProjetoAsync("fila-api");
            var agora = DateTime.UtcNow;
            var (dona, fluxoDono) = await c.NovaEntregaAsync("Dona do PRD", agora, projeto);
            var (_, fluxoNaFila) = await c.NovaEntregaAsync("Esperando", agora.AddMinutes(1), projeto);
            await c.OcuparAsync(projeto, AmbienteDeploy.Producao, fluxoDono);
            await c.EnfileirarAsync(projeto, AmbienteDeploy.Producao, fluxoDono, fluxoNaFila);

            var linha = Linha(await PainelAsync(c), "fila-api");

            Estado(linha, "prd").Should().Be("em-fila");
            linha["prd"]!["entregaId"]!.GetValue<Guid>().Should().Be(dona);
            Estado(linha, "hml").Should().Be("livre");
        }

        [Fact, DisplayName("Critério 12: o QA não tem fila: Etapa qa em andamento ou bloqueada de Fluxo vivo ocupa; superado, Entrega cancelada ou concluída não")]
        public async Task Qa()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            var andando = await c.NovoProjetoAsync("qa-andando");
            var travado = await c.NovoProjetoAsync("qa-travado");
            var vazio = await c.NovoProjetoAsync("qa-vazio");
            var agora = DateTime.UtcNow;

            var (entrega, fluxo) = await c.NovaEntregaAsync("Testando no QA", agora, andando);
            await c.EtapaAsync(fluxo, "qa", "aguardando-aprovacao", agora);
            var (travada, fluxoTravado) = await c.NovaEntregaAsync("Travada no QA", agora, travado);
            await c.EtapaAsync(fluxoTravado, "qa", "bloqueada", agora, "gate.bloqueado");
            var (_, superado) = await c.NovaEntregaAsync("QA superado", agora, vazio);
            await c.EtapaAsync(superado, "qa", "executando", agora);
            await c.SuperarAsync(superado);
            var (_, cancelada) = await c.NovaEntregaAsync("QA cancelada", agora, vazio);
            await c.EtapaAsync(cancelada, "qa", "executando", agora);
            await c.CancelarEntregaAsync(cancelada);

            var painel = await PainelAsync(c);

            Estado(Linha(painel, "qa-andando"), "qa").Should().Be("ocupado");
            Linha(painel, "qa-andando")["qa"]!["entregaId"]!.GetValue<Guid>().Should().Be(entrega);
            Linha(painel, "qa-andando")["qa"]!["entregaNome"]!.GetValue<string>().Should().Be("Testando no QA");
            Estado(Linha(painel, "qa-travado"), "qa").Should().Be("bloqueado");
            Linha(painel, "qa-travado")["qa"]!["entregaId"]!.GetValue<Guid>().Should().Be(travada);
            Estado(Linha(painel, "qa-vazio"), "qa").Should().Be("livre");
        }

        [Fact, DisplayName("Critério 12: só entram os Projetos das Aplicações com papel; o filtro de Aplicação restringe")]
        public async Task EscopoEFiltro()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            await c.NovoProjetoAsync("meu-projeto");
            var alheia = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo, comPapel: false);
            var projetoAlheio = await alheia.NovoProjetoAsync("projeto-alheio");
            var (_, fluxoAlheio) = await alheia.NovaEntregaAsync("Entrega alheia", DateTime.UtcNow, projetoAlheio);
            await alheia.OcuparAsync(projetoAlheio, AmbienteDeploy.Hml, fluxoAlheio);

            var painel = await PainelAsync(c);
            var nomes = painel["ambientes"]!.AsArray().Select(a => a!["projeto"]!["nome"]!.GetValue<string>()).ToList();

            nomes.Should().Equal("meu-projeto");
            painel.ToJsonString().Should().NotContain("Entrega alheia").And.NotContain("projeto-alheio");

            var outra = await c.NovoProjetoAsync("segundo-projeto");
            (await PainelAsync(c, $"?aplicacaoId={Guid.NewGuid()}"))["ambientes"]!.AsArray().Should().BeEmpty();
            (await PainelAsync(c, $"?aplicacaoId={c.Aplicacao.PublicId}"))["ambientes"]!.AsArray().Should().HaveCount(2);
            (await PainelAsync(c, $"?aplicacaoId={alheia.Aplicacao.PublicId}"))["ambientes"]!.AsArray().Should().BeEmpty();
            outra.Should().NotBeNull();
        }

        [Fact, DisplayName("Critério 12: Projeto inativo e Projeto da própria Esteira não entram na grade")]
        public async Task ProjetoInativoEDaEsteiraFicamFora()
        {
            var c = await CenarioDoPainelX2.CriarAsync(_infra, Prefixo);
            await c.NovoProjetoAsync("ativo-api");
            var inativo = await c.NovoProjetoAsync("inativo-api");
            await c.NovoProjetoAsync("esteira-api");
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var p = await ctx.Set<ProjetoEntity>().FindAsync(inativo.Id);
                p!.Alterar(p.Stack, false);
                await ctx.SaveChangesAsync();
            }

            var painel = await PainelAsync(c);
            var nomes = painel["ambientes"]!.AsArray().Select(a => a!["projeto"]!["nome"]!.GetValue<string>()).ToList();

            nomes.Should().Equal("ativo-api");
        }

        public async ValueTask DisposeAsync() => await ResiduoX2.EncerrarAsync(_infra, Prefixo);
    }
}
