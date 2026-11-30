using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Pipeline;
using Esteira.Application.Eventos;
using Esteira.Application.Excecoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Data.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Esteira.Integration.Tests.Pipeline
{
    // E3.3, critério 14: o Atalho não dispensa o gate de produção (Achado alto sem Exceção continua barrando) e qa/hml `pulada` não contam
    // como bloqueadas na `pipeline.etapa-anterior-bloqueada`. PostgreSQL real; o Atalho roda pelo handler real, o gate pela rota real.
    [Trait("Fatia", "E3")]
    public sealed class AtalhoGateIntactoTests(PipelineApiReal api, InfraestruturaFixture infra) : IClassFixture<PipelineApiReal>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private readonly HttpClient _cliente = api.WithWebHostBuilder(b => b.UseSetting("Features:E1b", "true")).CreateClient();

        // Fluxo com SHA, qa bloqueada (resultado.bloqueado) e o Atalho já usado: qa e hml puladas, prd aguardando-aprovacao.
        private async Task<CenarioDePipeline> CenarioComAtalhoAsync()
        {
            var c = await CenarioDePipeline.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
                fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, DateTime.UtcNow).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Qa).Bloquear("resultado.bloqueado", DateTime.UtcNow).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var escrita = ContextoDoCadastro.Novo(infra);
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns("sub-pub");
            usuario.Nome.Returns("Pub");
            usuario.EhMor.Returns(true);
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.ObterAcessoAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new AcessoAplicacao(true, []));
            var handler = new UsarAtalhoHandler(new EntregaRepositorio(escrita), autorizacao, Substitute.For<IAcessoAplicacaoQuery>(), new UnitOfWork(escrita),
                Substitute.For<IAuditoria>(), usuario, TimeProvider.System, Substitute.For<IPublicadorDeEventos>(), Substitute.For<ICriadorDeLote>());
            var r = await handler.Handle(new UsarAtalhoCommand(c.Entrega.PublicId, c.Fluxo.PublicId, "Diretoria", "ordem da diretoria para o hotfix", false, null), Ct);
            r.IsSuccess.Should().BeTrue(string.Join(",", r.Errors.Select(e => e.Code)));
            return c;
        }

        private async Task<EstadoEtapa> EstadoAsync(CenarioDePipeline c, EtapaDoFluxo etapa)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return (await ctx.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.FluxoId == c.Fluxo.Id && e.Etapa == etapa, Ct)).Estado;
        }

        [Fact, DisplayName("14: depois do Atalho, o esteira-gate de production com Achado alto sem Exceção segue barrando (409 gate.bloqueado) e bloqueia a prd")]
        public async Task GateDeProducaoSegueBarrando()
        {
            var c = await CenarioComAtalhoAsync();
            (await EstadoAsync(c, EtapaDoFluxo.Qa), await EstadoAsync(c, EtapaDoFluxo.Hml), await EstadoAsync(c, EtapaDoFluxo.Prd))
                .Should().Be((EstadoEtapa.Pulada, EstadoEtapa.Pulada, EstadoEtapa.AguardandoAprovacao));
            var corpo = new JsonObject
            {
                ["process"] = "fluxo", ["env"] = "production", ["entrega_id"] = c.Entrega.PublicId.ToString(), ["fluxo_id"] = c.Fluxo.PublicId.ToString(),
                ["sha"] = CenarioDePipeline.Sha, ["projeto"] = c.Caminho, ["pipeline_id"] = "702",
                ["analises"] = new JsonArray(new JsonObject
                {
                    ["fonte"] = "opengrep", ["tipo"] = "ferramenta", ["escopo"] = "artefato", ["veredito"] = "reprovado",
                    ["achados"] = new JsonArray(new JsonObject { ["severidade"] = "high", ["titulo"] = "SQL injection", ["regra_id"] = "csharp.sqli", ["arquivo"] = "a.cs", ["linha"] = 1, ["descricao"] = "d" })
                })
            };
            var pedido = new HttpRequestMessage(HttpMethod.Post, "/api/pipeline/v2/gate") { Content = new StringContent(corpo.ToJsonString(), Encoding.UTF8, "application/json") };
            pedido.Headers.TryAddWithoutValidation("Authorization", "Bearer " + api.Emissor.IdToken(c.Caminho));

            var resposta = await _cliente.SendAsync(pedido, Ct);

            resposta.StatusCode.Should().Be(HttpStatusCode.Conflict);
            JsonNode.Parse(await resposta.Content.ReadAsStringAsync(Ct))!["errors"]![0]!["code"]!.GetValue<string>().Should().Be("gate.bloqueado");
            (await EstadoAsync(c, EtapaDoFluxo.Prd)).Should().Be(EstadoEtapa.Bloqueada);
        }

        [Theory, DisplayName("14: qa e hml puladas pelo Atalho não contam como bloqueadas: a promoção não responde pipeline.etapa-anterior-bloqueada")]
        [InlineData("hml")]
        [InlineData("production")]
        public async Task PuladasNaoBarramPromocao(string env)
        {
            var c = await CenarioComAtalhoAsync();
            await using var escrita = ContextoDoCadastro.Novo(infra);
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var handler = new AbrirPipelineHandler(
                new ProjetoPorCaminhoQuery(leitura), new EntregaRepositorio(escrita), new ProjetoRepositorio(escrita),
                new OcupacaoAmbienteRepositorio(escrita), new DestinosDaPipelineQuery(leitura), new UnitOfWork(escrita), TimeProvider.System,
                new TetoCustoDaAplicacaoQuery(leitura), new OpcoesAgentesFixas());

            var r = await handler.ExecutarAsync(
                new AbrirPipelineEntrada("promocao", env, c.Entrega.PublicId, c.Fluxo.PublicId, CenarioDePipeline.Sha, c.Caminho, "2", null, "fulano", "motivo", false), Ct);

            r.Errors.Select(e => e.Code).Should().NotContain("pipeline.etapa-anterior-bloqueada");
        }
    }
}
