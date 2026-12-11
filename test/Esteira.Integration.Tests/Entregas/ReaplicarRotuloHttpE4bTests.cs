using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E4b.6 (critérios 7, 13, 14, 15) na borda HTTP: POST rotulo/reaplicar e a leitura da Entrega; PostgreSQL real, sessão simulada.
    [Trait("Fatia", "E4b")]
    public sealed class ReaplicarRotuloHttpE4bTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public ReaplicarRotuloHttpE4bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = api.WithWebHostBuilder(b => Config(b, "true"));
            _desligada = api.WithWebHostBuilder(b => Config(b, ""));
        }

        private static void Config(Microsoft.AspNetCore.Hosting.IWebHostBuilder b, string e4b)
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E4b", e4b);
        }

        private static string Entrega(Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}";
        private static string Rota(Cenario c) => $"{Entrega(c)}/fluxos/{c.Pipeline.Fluxo.PublicId}/rotulo/reaplicar";

        // Fluxo com número, prd concluída e o rótulo que falhou (o que o webhook do rotulo deixaria).
        private async Task<Cenario> CenaAsync(bool rotuloFalhou = true)
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PessoaEntity.Criar(c.Publicador, "Publicadora", $"{c.Publicador}@x.com", Agora));
            await ctx.SaveChangesAsync(Ct);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.Etapa(EtapaDoFluxo.Qa).Pular("p", "m", Agora.AddMinutes(-30));
            fluxo.Etapa(EtapaDoFluxo.Hml).Pular("p", "m", Agora.AddMinutes(-30));
            fluxo.AplicarAprovacao(Agora.AddMinutes(-30));
            var quem = await ctx.Set<PessoaEntity>().SingleAsync(p => p.Sub == c.Publicador, Ct);
            fluxo.Etapa(EtapaDoFluxo.Prd).Confirmar(quem, long.MaxValue, true, null, Agora.AddMinutes(-25)).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(7001, Agora.AddMinutes(-20));
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(-10)).IsSuccess.Should().BeTrue();
            fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();
            if (rotuloFalhou)
                fluxo.RegistrarRotuloFalhou(Agora.AddMinutes(-5));
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        [Fact, DisplayName("14: Publicador reaplica: 204, tentativa 1, falha limpa e Ação rotular nova gravada; segundo clique: 409")]
        public async Task Reaplica()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Publicador);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Rota(c), sessao);
            var segundo = await EnviarAsync(_ligada, HttpMethod.Post, Rota(c), sessao);

            r.StatusCode.Should().Be(HttpStatusCode.NoContent);
            segundo.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(segundo)).Should().Be("rotulo.reaplicacao-invalida");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = await ctx.Set<FluxoEntity>().AsNoTracking().SingleAsync(f => f.Id == c.Pipeline.Fluxo.Id, Ct);
            (fluxo.TentativasDeRotulo, fluxo.RotuloFalhouEm).Should().Be((1, (DateTime?)null));
            (await ctx.Set<AcaoBotEntity>().CountAsync(a => a.FluxoId == fluxo.Id && a.Tipo == TipoAcaoBot.Rotular, Ct)).Should().Be(1);
        }

        [Fact, DisplayName("14: 409 sem rótulo falho, 403 Aprovador técnico, 404 sem papel e Entrega inexistente")]
        public async Task Recusas()
        {
            var c = await CenaAsync(rotuloFalhou: false);
            (await EnviarAsync(_ligada, HttpMethod.Post, Rota(c), await SessaoAsync(_ligada, c.Publicador))).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await EnviarAsync(_ligada, HttpMethod.Post, Rota(c), await SessaoAsync(_ligada, c.Aprovador))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await EnviarAsync(_ligada, HttpMethod.Post, Rota(c), await SessaoAsync(_ligada, c.Outro))).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EnviarAsync(_ligada, HttpMethod.Post, $"/api/v1/entregas/{Guid.NewGuid()}/fluxos/{Guid.NewGuid()}/rotulo/reaplicar",
                await SessaoAsync(_ligada, c.Publicador))).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        [Fact, DisplayName("16: Features:E4b desligada: a rota responde 404, nada é gravado, e a leitura não traz versao")]
        public async Task FlagDesligada()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_desligada, c.Publicador);

            (await EnviarAsync(_desligada, HttpMethod.Post, Rota(c), sessao)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            var leitura = await JsonAsync(await EnviarAsync(_desligada, HttpMethod.Get, Entrega(c), sessao));
            leitura["fluxos"]![0]!["versao"].Should().BeNull();
            leitura["fluxos"]![0]!["permissoes"]!["podeReaplicarRotulo"].Should().BeNull();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<FluxoEntity>().AsNoTracking().SingleAsync(f => f.Id == c.Pipeline.Fluxo.Id, Ct)).TentativasDeRotulo.Should().Be(0);
        }

        [Fact, DisplayName("7/13/15: leitura com Features:E4b traz versao.numero, rótulo falhou, prd concluída e podeReaplicarRotulo")]
        public async Task Leitura()
        {
            var c = await CenaAsync();

            var corpo = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Entrega(c), await SessaoAsync(_ligada, c.Publicador)));

            var f = corpo["fluxos"]![0]!;
            f["versao"]!["numero"]!.GetValue<string>().Should().Be("1.0.0");
            f["versao"]!["prevista"].Should().BeNull();
            f["versao"]!["rotulo"]!["estado"]!.GetValue<string>().Should().Be("falhou");
            f["versao"]!["rotulo"]!["aplicadoEm"].Should().BeNull();
            f["permissoes"]!["podeReaplicarRotulo"]!.GetValue<bool>().Should().BeTrue();
            f["permissoes"]!["podeAlterarTipo"]!.GetValue<bool>().Should().BeFalse();
            f["etapas"]!.AsArray().Single(e => e!["etapa"]!.GetValue<string>() == "prd")!["estado"]!.GetValue<string>().Should().Be("concluido");
        }
    }
}
