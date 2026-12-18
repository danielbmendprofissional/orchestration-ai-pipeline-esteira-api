using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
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
using NSubstitute;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.3 (critérios 11, 12 e 13), PostgreSQL real: a Liberação decidida, o webhook da pipeline `liberacao` (failed e depois success) e a
    // Reexecução pela rota. O webhook entra pelo ITratadorDeWebhookGitLab do contêiner (o mesmo que a rota /api/webhooks/gitlab chama).
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // E7.6: o leitor de divergência e as Ações ler-flags são globais (banco e filas divididos); estes testes não rodam em paralelo entre si
    public sealed class LiberacaoPipelineHttpE7Tests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _api;

        public LiberacaoPipelineHttpE7Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            GitLabDaLiberacaoFalso.Configurar(_gitlab);
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:E1b", "true");
                b.UseSetting("Features:E3", "true");
                b.UseSetting("Features:E4", "true");
                b.UseSetting("Features:E7", "true");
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
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(Esteira.Integration.Tests.Pipeline.CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, Agora).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            return (c, negocio);
        }

        // O consumer pede ao GitLab e grava o PipelineId na Ação, que segue executando até o webhook.
        private async Task<long> AguardarPipelineAsync(long acaoId)
        {
            for (var i = 0; i < 100; i++)
            {
                await using var ctx = ContextoDoCadastro.Novo(_infra);
                var acao = await ctx.Set<AcaoBotEntity>().AsNoTracking().SingleAsync(a => a.Id == acaoId, Ct);
                if (acao.PipelineId is { } id)
                {
                    acao.Estado.Should().Be(EstadoAcaoBot.Executando);
                    return id;
                }
                await Task.Delay(200, Ct);
            }
            await using var ultimo = ContextoDoCadastro.Novo(_infra);
            var final = await ultimo.Set<AcaoBotEntity>().AsNoTracking().SingleAsync(a => a.Id == acaoId, Ct);
            throw new TimeoutException($"O consumer não criou a pipeline da Ação (estado {final.Estado}, erro {final.CodigoErro}).");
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

        private async Task<(FlagDoAmbienteEntity Flag, LiberacaoDaFatiaEntity Lib, List<AcaoBotEntity> Acoes, EntregaEntity Entrega)> LerAsync(Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return (
                await ctx.Set<FlagDoAmbienteEntity>().AsNoTracking().SingleAsync(f => f.ProjetoId == c.Pipeline.Projeto.Id, Ct),
                await ctx.Set<LiberacaoDaFatiaEntity>().AsNoTracking().SingleAsync(l => l.AplicacaoId == c.Id && l.CodigoFatia == "B2", Ct),
                await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.AplicacaoId == c.Id && a.Tipo == TipoAcaoBot.Liberar).OrderBy(a => a.Id).ToListAsync(Ct),
                await ctx.Set<EntregaEntity>().AsNoTracking().SingleAsync(e => e.Id == c.Pipeline.Entrega.Id, Ct));
        }

        [Fact, DisplayName("11, 12 e 13: pipeline failed leva a Fatia a falha-ao-liberar (flag falhou, Ligado=true); Reexecutar grava a tentativa 1; success libera a Fatia e conclui a Entrega")]
        public async Task FalhaReexecutaELibera()
        {
            var (c, negocio) = await CenaAsync();
            var sessao = await SessaoAsync(_api, negocio);
            var liberar = await EnviarAsync(_api, HttpMethod.Post, $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/liberacao", sessao, new { fatias = new[] { "B2" } });
            liberar.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var primeira = (await LerAsync(c)).Acoes.Should().ContainSingle().Subject;
            var pipeline1 = await AguardarPipelineAsync(primeira.Id);

            await WebhookAsync(c, pipeline1, "failed");
            await WebhookAsync(c, pipeline1, "failed"); // reentrega do webhook

            var depoisDaFalha = await LerAsync(c);
            (depoisDaFalha.Flag.Ligado, depoisDaFalha.Flag.Estado).Should().Be((true, EstadoDoFlag.Falhou));
            depoisDaFalha.Lib.Estado.Should().Be(EstadoLiberacao.FalhaAoLiberar);
            depoisDaFalha.Acoes.Single().Estado.Should().Be(EstadoAcaoBot.Falhou);
            depoisDaFalha.Entrega.Situacao.Should().Be(SituacaoEntrega.Aberta);

            var reexecutar = await EnviarAsync(_api, HttpMethod.Post, $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fatias/b2/liberacao/reexecutar", sessao, null);
            reexecutar.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var depoisDaReexecucao = await LerAsync(c);
            depoisDaReexecucao.Lib.Estado.Should().Be(EstadoLiberacao.Liberando);
            depoisDaReexecucao.Flag.Estado.Should().Be(EstadoDoFlag.Aplicando);
            depoisDaReexecucao.Acoes.Should().HaveCount(2);
            var nova = depoisDaReexecucao.Acoes[1];
            (nova.ChaveIdempotencia.EndsWith(":liberar:producao:1", StringComparison.Ordinal), nova.Estado, nova.Comentario).Should().Be((true, EstadoAcaoBot.Pedida, "B2"));

            var outra = await EnviarAsync(_api, HttpMethod.Post, $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fatias/B2/liberacao/reexecutar", sessao, null);
            outra.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(outra)).Should().Be("liberacao.reexecucao-invalida");

            var pipeline2 = await AguardarPipelineAsync(nova.Id);
            await WebhookAsync(c, pipeline2, "success");

            var final = await LerAsync(c);
            (final.Flag.Ligado, final.Flag.Estado).Should().Be((true, EstadoDoFlag.Aplicado));
            final.Lib.Estado.Should().Be(EstadoLiberacao.Liberada);
            final.Lib.LiberadaEm.Should().NotBeNull();
            final.Acoes[1].Estado.Should().Be(EstadoAcaoBot.Confirmada);
            final.Entrega.Situacao.Should().Be(SituacaoEntrega.Encerrada);
        }
    }
}
