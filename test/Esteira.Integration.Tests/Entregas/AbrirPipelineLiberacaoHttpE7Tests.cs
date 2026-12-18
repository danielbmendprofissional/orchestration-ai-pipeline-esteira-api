using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.6 (critério 10 pela borda HTTP, id_token do GitLab falso): esteira-abrir de `liberacao` e `flag` com a API de verdade e PostgreSQL real.
    // Com Features:E7 ligada: precisa da Ação correspondente executando e devolve o feature_flags completo de produção; desligada, recusa como na E5.
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // E7.6: o leitor de divergência e as Ações ler-flags são globais (banco e filas divididos); estes testes não rodam em paralelo entre si
    public sealed class AbrirPipelineLiberacaoHttpE7Tests : IClassFixture<PipelineApiReal>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private readonly InfraestruturaFixture _infra;
        private readonly PipelineApiReal _base;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public AbrirPipelineLiberacaoHttpE7Tests(PipelineApiReal api, InfraestruturaFixture infra)
        {
            _base = api;
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        private static WebApplicationFactory<Program> Com(PipelineApiReal api, string e7) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E7", e7);
            b.ConfigureTestServices(SemLeitorPeriodicoDeFlags.Remover);
        });

        // Fluxo com SHA e prd concluida, o flag de B2 já ligado no banco e a Ação do tipo pedido executando (como o consumer a deixa).
        private async Task<CenarioDePipeline> CenaAsync(TipoAcaoBot? acao)
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
            fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, DateTime.UtcNow).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", DateTime.UtcNow.AddMinutes(1)).IsSuccess.Should().BeTrue();
            var flag = FlagDoAmbienteEntity.Criar(c.Projeto.Id, "B2", true, "sub-0", DateTime.UtcNow);
            flag.MarcarAplicado(DateTime.UtcNow);
            ctx.Add(flag);
            if (acao is { } tipo)
            {
                var a = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projeto.Id, fluxo.Id, tipo, AmbienteDeploy.Producao, 0, c.Pessoa.Id, DateTime.UtcNow).Value;
                a.Iniciar(DateTime.UtcNow).IsSuccess.Should().BeTrue();
                ctx.Add(a);
            }
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task<HttpResponseMessage> AbrirAsync(WebApplicationFactory<Program> api, CenarioDePipeline c, string process, bool somenteLeitura = false)
        {
            var corpo = new JsonObject
            {
                ["process"] = process, ["env"] = "production", ["entrega_id"] = c.Entrega.PublicId.ToString(), ["fluxo_id"] = c.Fluxo.PublicId.ToString(),
                ["sha"] = CenarioDePipeline.Sha, ["projeto"] = c.Caminho, ["pipeline_id"] = "7001", ["versao"] = "",
                ["atalho_por"] = "", ["atalho_motivo"] = "", ["flag_somente_leitura"] = somenteLeitura
            };
            var pedido = new HttpRequestMessage(HttpMethod.Post, "/api/pipeline/v2/abrir")
            {
                Content = new StringContent(corpo.ToJsonString(), Encoding.UTF8, "application/json")
            };
            pedido.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _base.Emissor.IdToken(c.Caminho));
            return await api.CreateClient().SendAsync(pedido, Ct);
        }

        [Theory, DisplayName("10: liberacao e flag com a Ação correspondente executando: 200 com o feature_flags completo de produção")]
        [InlineData("liberacao", TipoAcaoBot.Liberar, false)]
        [InlineData("flag", TipoAcaoBot.AplicarFlags, false)]
        [InlineData("flag", TipoAcaoBot.LerFlags, true)]
        public async Task Aceita(string process, TipoAcaoBot acao, bool somenteLeitura)
        {
            var c = await CenaAsync(acao);

            var r = await AbrirAsync(_ligada, c, process, somenteLeitura);

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!["feature_flags"]!.GetValue<string>().Should().Be("B2=true");
        }

        [Theory, DisplayName("10: sem a Ação correspondente executando: recusa (pipeline.sem-acao-de-flag), nada gravado")]
        [InlineData("liberacao")]
        [InlineData("flag")]
        public async Task SemAcao(string process)
        {
            var c = await CenaAsync(acao: null);

            var r = await AbrirAsync(_ligada, c, process);

            r.IsSuccessStatusCode.Should().BeFalse();
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("pipeline.sem-acao-de-flag");
        }

        [Theory, DisplayName("22: Features:E7 desligada: liberacao e flag são recusados como na E5 (processo não suportado), mesmo com a Ação executando")]
        [InlineData("liberacao", TipoAcaoBot.Liberar)]
        [InlineData("flag", TipoAcaoBot.AplicarFlags)]
        public async Task Desligada(string process, TipoAcaoBot acao)
        {
            var c = await CenaAsync(acao);

            var r = await AbrirAsync(_desligada, c, process);

            r.IsSuccessStatusCode.Should().BeFalse();
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("pipeline.processo-nao-suportado");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<FlagDoAmbienteEntity>().CountAsync(f => f.ProjetoId == c.Projeto.Id, Ct)).Should().Be(1);
        }
    }
}
