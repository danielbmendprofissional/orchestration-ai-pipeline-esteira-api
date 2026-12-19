using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E7b.3 (critério 4), PostgreSQL real: Liberar depois pela rota, o webhook da pipeline `flag` (failed, depois success da Reexecução)
    // atualizando o flag e a Fatia, a reentrega do webhook e a Ação AplicarFlags (nunca Liberar) na tentativa 1.
    [Trait("Fatia", "E7b")]
    [Collection("LeitorDeFlags")]
    public sealed class LiberadaDepoisPipelineHttpE7bTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _api;

        public LiberadaDepoisPipelineHttpE7bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            GitLabDaLiberacaoFalso.Configurar(_gitlab);
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:E1b", "true");
                b.UseSetting("Features:E3", "true");
                b.UseSetting("Features:E4", "true");
                b.UseSetting("Features:E7", "true");
                b.UseSetting("Features:E7b", "true");
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<IGitLab>();
                    s.AddSingleton(_gitlab);
                });
            });
        }

        private async Task<(Cenario Base, string Negocio)> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var negocio = $"sub-n-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, negocio, PapelAplicacao.AprovadorNegocio));
            ctx.Add(PessoaEntity.Criar(negocio, "Negocio", $"{negocio}@x.com", Agora));
            ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B2", semFlag: false, Agora));
            var fluxo = (await new Esteira.Data.Entregas.EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, Agora).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            await ctx.MarcarDecididaAsync(c.Pipeline.Entrega.Id, Ct);
            return (c, negocio);
        }

        private async Task<long> AguardarPipelineAsync(long acaoId)
        {
            for (var i = 0; i < 100; i++)
            {
                await using var ctx = ContextoDoCadastro.Novo(_infra);
                var acao = await ctx.Set<AcaoBotEntity>().AsNoTracking().SingleAsync(a => a.Id == acaoId, Ct);
                if (acao.PipelineId is { } id)
                    return id;
                await Task.Delay(200, Ct);
            }
            throw new TimeoutException("O consumer não criou a pipeline da Ação.");
        }

        private async Task WebhookAsync(Cenario c, long pipeline, string status)
        {
            var corpo = System.Text.Json.JsonSerializer.Serialize(new
            {
                object_attributes = new { id = pipeline, status, @ref = "fluxo/x", sha = "abc", finished_at = "2026-12-15 11:00:00 UTC" },
                project = new { path_with_namespace = c.Pipeline.Projeto.Caminho }
            });
            using var escopo = _api.Services.CreateScope();
            var r = await escopo.ServiceProvider.GetRequiredService<ITratadorDeWebhookGitLab>().TratarAsync("Pipeline Hook", corpo, Ct);
            r.IsSuccess.Should().BeTrue();
        }

        private async Task<(FlagDoAmbienteEntity Flag, LiberacaoDaFatiaEntity Lib, List<AcaoBotEntity> Acoes)> LerAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return (
                await ctx.Set<FlagDoAmbienteEntity>().AsNoTracking().SingleAsync(f => f.ProjetoId == c.Pipeline.Projeto.Id && f.CodigoFatia == "B2", Ct),
                await ctx.Set<LiberacaoDaFatiaEntity>().AsNoTracking().SingleAsync(l => l.AplicacaoId == c.Id && l.CodigoFatia == "B2", Ct),
                await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.AplicacaoId == c.Id && a.Tipo != TipoAcaoBot.LerFlags).OrderBy(a => a.Id).ToListAsync(Ct));
        }

        [Fact, DisplayName("4 e 12: webhook failed leva a Fatia liberada depois a falha-ao-liberar (flag falhou, Ligado=true); Reexecutar grava AplicarFlags tentativa 1; success libera a Fatia")]
        public async Task FalhaReexecutaELibera()
        {
            var (c, negocio) = await CenaAsync();
            var sessao = await SessaoAsync(_api, negocio);
            var liberar = await EnviarAsync(_api, HttpMethod.Post, $"/api/v1/aplicacoes/{c.AplicacaoId}/fatias/B2/liberar", sessao, new { });
            liberar.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var primeira = (await LerAsync(c)).Acoes.Should().ContainSingle().Subject;
            primeira.Tipo.Should().Be(TipoAcaoBot.AplicarFlags);
            var pipeline1 = await AguardarPipelineAsync(primeira.Id);

            await WebhookAsync(c, pipeline1, "failed");
            await WebhookAsync(c, pipeline1, "failed"); // reentrega do webhook

            var depoisDaFalha = await LerAsync(c);
            (depoisDaFalha.Flag.Ligado, depoisDaFalha.Flag.Estado).Should().Be((true, EstadoDoFlag.Falhou));
            (depoisDaFalha.Lib.Estado, depoisDaFalha.Lib.LiberadaDepois).Should().Be((EstadoLiberacao.FalhaAoLiberar, true));

            var reexecutar = await EnviarAsync(_api, HttpMethod.Post, $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fatias/B2/liberacao/reexecutar", sessao, null);
            reexecutar.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var depoisDaReexecucao = await LerAsync(c);
            (depoisDaReexecucao.Lib.Estado, depoisDaReexecucao.Flag.Estado).Should().Be((EstadoLiberacao.Liberando, EstadoDoFlag.Aplicando));
            depoisDaReexecucao.Acoes.Should().HaveCount(2).And.OnlyContain(a => a.Tipo == TipoAcaoBot.AplicarFlags);
            var nova = depoisDaReexecucao.Acoes[1];
            nova.ChaveIdempotencia.Should().EndWith(":aplicar-flags:producao:1");

            var pipeline2 = await AguardarPipelineAsync(nova.Id);
            await WebhookAsync(c, pipeline2, "success");
            await WebhookAsync(c, pipeline2, "success"); // reentrega

            var final = await LerAsync(c);
            (final.Flag.Ligado, final.Flag.Estado).Should().Be((true, EstadoDoFlag.Aplicado));
            (final.Lib.Estado, final.Lib.LiberadaDepois).Should().Be((EstadoLiberacao.Liberada, true));
            final.Lib.LiberadaEm.Should().NotBeNull();
            final.Acoes[1].Estado.Should().Be(EstadoAcaoBot.Confirmada);
        }
    }
}
