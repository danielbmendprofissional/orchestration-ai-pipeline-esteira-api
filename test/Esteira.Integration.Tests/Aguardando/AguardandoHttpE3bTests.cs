using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Aguardando
{
    // E3b.2, critérios 1, 2, 3, 4, 5 e 7: GET /api/v1/aguardando com PostgreSQL real e sessão simulada. O banco é do assembly: as asserções
    // olham só os ids das Entregas/Exceções criadas aqui (o MOR vê as dos outros testes).
    [Trait("Fatia", "E3b")]
    public sealed class AguardandoHttpE3bTests : IClassFixture<ApiDeTeste>
    {
        private const string Rota = "/api/v1/aguardando";

        private readonly InfraestruturaFixture _infra;
        private readonly ApiDeTeste _api;
        private readonly WebApplicationFactory<Program> _ligada;

        public AguardandoHttpE3bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _api = api;
            _infra = infra;
            _ligada = Com(("E3b", "true"), ("E3", "true"), ("E3c", "true"), ("P1", "true"), ("E4", "true"), ("E7", "true"));
        }

        private WebApplicationFactory<Program> Com(params (string Flag, string Valor)[] flags)
            => _api.WithWebHostBuilder(b => { foreach (var (f, v) in flags) b.UseSetting($"Features:{f}", v); });

        private static string Sub(string p) => $"sub-{p}-{Guid.NewGuid():N}";

        private async Task<string> Sessao(string sub, params string[] perfis) => await SessaoAsync(_ligada, sub, perfis);

        private async Task<List<JsonNode>> ItensAsync(string sub, bool mor = false, Guid? aplicacao = null)
        {
            var url = aplicacao is null ? Rota : $"{Rota}?aplicacao={aplicacao}";
            var r = await EnviarAsync(_ligada, HttpMethod.Get, url, await Sessao(sub, mor ? ["mor"] : []), tamanho: 100);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return [.. (await JsonAsync(r)).AsArray().Select(i => i!)];
        }

        private static string[] Ids(IEnumerable<JsonNode> itens) => [.. itens.Select(i => i["id"]!.GetValue<string>())];

        private async Task DarPapelAsync(long aplicacaoId, string sub, PapelAplicacao papel)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(aplicacaoId, sub, papel));
            await ctx.SaveChangesAsync(Ct);
        }

        // qa aguardando-aprovacao no Fluxo da Entrega do cenário.
        private async Task QaAguardandoAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(5000, Agora.AddMinutes(-5)).IsSuccess.Should().BeTrue();
            qa.AplicarStatusDaPipeline("success", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
        }

        // qa e hml pulados: a produção passa a aguardar a confirmação do Publicador.
        private async Task ProducaoAguardandoAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("sub-x", "motivo do atalho", Agora.AddMinutes(-9)).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("sub-x", "motivo do atalho", Agora.AddMinutes(-8)).IsSuccess.Should().BeTrue();
            fluxo.AplicarAprovacao(Agora.AddMinutes(-7)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
        }

        // Produção concluída e Liberação ainda não decidida (a Entrega espera o Aprovador de negócio).
        private async Task PublicadaAguardandoLiberacaoAsync(Cenario c)
        {
            await ProducaoAguardandoAsync(c);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            var outra = PessoaEntity.Criar(Sub("conf"), "Confirma", "c@x.com", Agora);
            ctx.Add(outra);
            await ctx.SaveChangesAsync(Ct);
            prd.Confirmar(outra, c.Pipeline.Pessoa.Id, false, null, Agora.AddMinutes(-6)).IsSuccess.Should().BeTrue();
            prd.IniciarExecucao(7000, Agora.AddMinutes(-5)).IsSuccess.Should().BeTrue();
            prd.AplicarStatusDaPipeline("success", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
        }

        private static string IdQa(Cenario c) => $"aprovar-etapa:{c.Pipeline.Entrega.PublicId}:qa";

        [Fact, DisplayName("Critério 2: o qa aguardando aprova só o Aprovador técnico da Aplicação e o MOR")]
        public async Task QaParaAprovadorTecnicoEMor()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await QaAguardandoAsync(c);

            var aprovador = await ItensAsync(c.Aprovador);
            var item = aprovador.Single(i => i["id"]!.GetValue<string>() == IdQa(c));
            item["secao"]!.GetValue<string>().Should().Be("decisoes");
            item["tipo"]!.GetValue<string>().Should().Be("aprovar-etapa");
            item["papel"]!.GetValue<string>().Should().Be("aprovador-tecnico");
            item["aplicacao"]!["id"]!.GetValue<Guid>().Should().Be(c.AplicacaoId);
            item["link"]!.GetValue<string>().Should().Be($"/aguardando#item={IdQa(c)}");
            item["acoes"]!.AsArray().Select(a => a!.GetValue<string>()).Should().Equal("aprovar", "reprovar");
            item["haMinutos"]!.GetValue<int>().Should().BeGreaterThanOrEqualTo(0);
            item["aviso"].Should().BeNull();

            Ids(await ItensAsync(c.Publicador)).Should().NotContain(IdQa(c));
            Ids(await ItensAsync(c.Membro)).Should().NotContain(IdQa(c));
            Ids(await ItensAsync(Sub("fora"))).Should().NotContain(IdQa(c));
            Ids(await ItensAsync(Sub("mor"), mor: true)).Should().Contain(IdQa(c));
        }

        [Fact, DisplayName("Critério 1: o filtro de Aplicação restringe e a rota exige sessão")]
        public async Task FiltroDeAplicacaoESessao()
        {
            var a = await new ExcecoesHttp(_infra).CriarAsync();
            var b = await new ExcecoesHttp(_infra).CriarAsync();
            await QaAguardandoAsync(a);
            await QaAguardandoAsync(b);
            await DarPapelAsync(b.Id, a.Aprovador, PapelAplicacao.AprovadorTecnico);

            Ids(await ItensAsync(a.Aprovador)).Should().Contain([IdQa(a), IdQa(b)]);
            Ids(await ItensAsync(a.Aprovador, aplicacao: b.AplicacaoId)).Should().Contain(IdQa(b)).And.NotContain(IdQa(a));
            (await EnviarAsync(_ligada, HttpMethod.Get, Rota, null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        [Fact, DisplayName("Critério 3: a produção aguardando confirmação aparece ao Publicador e ao MOR, não ao Aprovador técnico")]
        public async Task ProducaoParaPublicador()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await ProducaoAguardandoAsync(c);
            var id = $"confirmar-producao:{c.Pipeline.Entrega.PublicId}:prd";

            var item = (await ItensAsync(c.Publicador)).Single(i => i["id"]!.GetValue<string>() == id);
            item["papel"]!.GetValue<string>().Should().Be("publicador");
            item["acoes"]!.AsArray().Select(a => a!.GetValue<string>()).Should().Equal("confirmar");

            Ids(await ItensAsync(c.Aprovador)).Should().NotContain(id);
            Ids(await ItensAsync(Sub("mor"), mor: true)).Should().Contain(id);
        }

        [Fact, DisplayName("Critério 4: Liberar Fatias aparece ao Aprovador de negócio e ao MOR")]
        public async Task LiberarFatiasParaAprovadorDeNegocio()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await PublicadaAguardandoLiberacaoAsync(c);
            var negocio = Sub("neg");
            await DarPapelAsync(c.Id, negocio, PapelAplicacao.AprovadorNegocio);
            var id = $"liberar-fatias:{c.Pipeline.Entrega.PublicId}";

            var item = (await ItensAsync(negocio)).Single(i => i["id"]!.GetValue<string>() == id);
            item["papel"]!.GetValue<string>().Should().Be("aprovador-negocio");
            item["acoes"]!.AsArray().Select(a => a!.GetValue<string>()).Should().Equal("liberar");

            Ids(await ItensAsync(c.Aprovador)).Should().NotContain(id);
            Ids(await ItensAsync(c.Publicador)).Should().NotContain(id);
            Ids(await ItensAsync(Sub("mor"), mor: true)).Should().Contain(id);
        }

        [Fact, DisplayName("Critério 5: a Exceção pendente aparece ao Aprovador técnico e ao MOR, não ao Publicador")]
        public async Task ExcecaoPendenteParaAprovadorTecnico()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var excecao = await new ExcecoesHttp(_infra).SemearAsync(c, $"chave-{Guid.NewGuid():N}");
            var id = $"aprovar-excecao:{excecao.PublicId}";

            var item = (await ItensAsync(c.Aprovador)).Single(i => i["id"]!.GetValue<string>() == id);
            item["tipo"]!.GetValue<string>().Should().Be("aprovar-excecao");

            Ids(await ItensAsync(c.Publicador)).Should().NotContain(id);
            Ids(await ItensAsync(Sub("mor"), mor: true)).Should().Contain(id);
        }

        [Fact, DisplayName("Critério 7: quem abriu a Entrega não vê a Decisão; o MOR que abriu vê com aviso de autoaprovação")]
        public async Task QuemAbriuNaoVeAPropriaDecisao()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await QaAguardandoAsync(c);
            var quemAbriu = c.Pipeline.Pessoa.Sub;
            await DarPapelAsync(c.Id, quemAbriu, PapelAplicacao.AprovadorTecnico);

            Ids(await ItensAsync(quemAbriu)).Should().NotContain(IdQa(c));

            var comoMor = (await ItensAsync(quemAbriu, mor: true)).Single(i => i["id"]!.GetValue<string>() == IdQa(c));
            comoMor["aviso"]!.GetValue<string>().ToLowerInvariant().Should().Contain("autoaprova");
        }

        [Fact, DisplayName("Critério 7: quem pediu a Exceção não a vê; o MOR que pediu vê com aviso")]
        public async Task QuemPediuAExcecaoNaoAVe()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var excecao = await new ExcecoesHttp(_infra).SemearAsync(c, $"chave-{Guid.NewGuid():N}", pedidaPor: c.Aprovador);
            var id = $"aprovar-excecao:{excecao.PublicId}";

            Ids(await ItensAsync(c.Aprovador)).Should().NotContain(id);
            (await ItensAsync(c.Aprovador, mor: true)).Single(i => i["id"]!.GetValue<string>() == id)["aviso"].Should().NotBeNull();
        }

        [Fact, DisplayName("Flag: sem Features:E3b, ou sem E3, E3c ou P1, a rota responde 404 sem corpo")]
        public async Task FlagsDesligadas()
        {
            (string, string)[] todas = [("E3b", "true"), ("E3", "true"), ("E3c", "true"), ("P1", "true")];
            foreach (var faltando in todas.Select(t => t.Item1))
            {
                var api = Com([.. todas.Select(t => t.Item1 == faltando ? (t.Item1, "false") : t)]);
                var r = await EnviarAsync(api, HttpMethod.Get, Rota, await SessaoAsync(api, Sub("f"), []));

                r.StatusCode.Should().Be(HttpStatusCode.NotFound, because: $"falta {faltando}");
                (await r.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
            }
        }
    }
}
