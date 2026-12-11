using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Esteira.Integration.Tests.Entregas
{
    // E4 review r11: o esteira-abrir do qa é fail-closed com a Etapa qa pulada pelo Atalho (409 pipeline.etapa-pulada, nada gravado),
    // e a corrida esteira-abrir x Atalho nunca deixa Artefato registrado com o qa pulado nem responde 500. PostgreSQL real.
    [Trait("Fatia", "E4")]
    public sealed class AbrirPipelineQaPuladoE4Tests : IClassFixture<PipelineApiReal>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // Segura as duas requisições depois de lerem a Entrega e antes de gravarem (só a primeira leitura de cada requisição).
        private sealed class RepositorioComBarreira(IEntregaRepositorio interno, Barrier barreira) : IEntregaRepositorio
        {
            private int _jaEsperou;

            public async Task<EntregaEntity?> ObterPorPublicIdAsync(Guid entregaPublicId, CancellationToken cancellationToken = default)
            {
                var entrega = await interno.ObterPorPublicIdAsync(entregaPublicId, cancellationToken);
                if (Interlocked.Exchange(ref _jaEsperou, 1) == 0 && !barreira.SignalAndWait(TimeSpan.FromSeconds(30), cancellationToken))
                    throw new TimeoutException("A outra requisição não chegou à barreira.");
                return entrega;
            }

            public Task AdicionarAsync(EntregaEntity entrega, CancellationToken cancellationToken = default) => interno.AdicionarAsync(entrega, cancellationToken);
            public Task<FluxoEntity?> ObterFluxoPorPublicIdAsync(Guid fluxoPublicId, CancellationToken cancellationToken = default) => interno.ObterFluxoPorPublicIdAsync(fluxoPublicId, cancellationToken);
            public Task<string?> ObterShaGravadoDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.ObterShaGravadoDoFluxoAsync(fluxoId, cancellationToken);
            public Task<bool> FluxoSuperadoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.FluxoSuperadoNoBancoAsync(fluxoId, cancellationToken);
            public Task<bool> QaPuladoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.QaPuladoNoBancoAsync(fluxoId, cancellationToken);
            public Task<EtapaDaPipeline?> ObterEtapaPorPipelineAsync(long projetoId, long pipelineGitLabId, CancellationToken cancellationToken = default) => interno.ObterEtapaPorPipelineAsync(projetoId, pipelineGitLabId, cancellationToken);
            public Task RecarregarAsync(EtapaFluxoEntity etapa, CancellationToken cancellationToken = default) => interno.RecarregarAsync(etapa, cancellationToken);
            public void Tocar(EntregaEntity entrega) => interno.Tocar(entrega);
            public void TocarEtapa(EtapaFluxoEntity etapa) => interno.TocarEtapa(etapa);
            public Task<FluxoParaDisparo?> ObterFluxoParaDisparoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.ObterFluxoParaDisparoAsync(fluxoId, cancellationToken);
            public Task<IReadOnlyList<string>> ListarVersoesDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default) => interno.ListarVersoesDoProjetoAsync(projetoId, cancellationToken);
        }

        private readonly InfraestruturaFixture _infra;
        private readonly PipelineApiReal _base;
        private readonly WebApplicationFactory<Program> _api;
        private Barrier? _barreira;

        public AbrirPipelineQaPuladoE4Tests(PipelineApiReal api, InfraestruturaFixture infra)
        {
            _base = api;
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:E1b", "true");
                b.UseSetting("Features:E3", "true");
                b.UseSetting("Features:E4", "true");
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<IEntregaRepositorio>();
                    s.AddScoped<IEntregaRepositorio>(sp =>
                    {
                        var real = new EntregaRepositorio(sp.GetRequiredService<EsteiraContext>());
                        return _barreira is null ? real : new RepositorioComBarreira(real, _barreira);
                    });
                });
            });
        }

        private async Task<HttpResponseMessage> AbrirAsync(CenarioDePipeline c)
        {
            var corpo = new JsonObject
            {
                ["process"] = "fluxo", ["env"] = "qa", ["entrega_id"] = c.Entrega.PublicId.ToString(), ["fluxo_id"] = c.Fluxo.PublicId.ToString(),
                ["sha"] = CenarioDePipeline.Sha, ["projeto"] = c.Caminho, ["pipeline_id"] = "7001", ["versao"] = "",
                ["atalho_por"] = "", ["atalho_motivo"] = "", ["flag_somente_leitura"] = false
            };
            var pedido = new HttpRequestMessage(HttpMethod.Post, "/api/pipeline/v2/abrir")
            {
                Content = new StringContent(corpo.ToJsonString(), Encoding.UTF8, "application/json")
            };
            pedido.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _base.Emissor.IdToken(c.Caminho));
            return await _api.CreateClient().SendAsync(pedido, Ct);
        }

        // Atalho por um MOR registrado (a orquestração da E4 exige Pessoa).
        private async Task<HttpResponseMessage> AtalhoAsync(CenarioDePipeline c)
        {
            var sub = $"sub-mor-{Guid.NewGuid():N}";
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(PessoaEntity.Criar(sub, "Mor de teste", $"{sub}@x.com", CenarioDeEntrega.T0));
                await ctx.SaveChangesAsync(Ct);
            }
            var tokens = ProvedorOidcFalso.Tokens("n", sub, ["mor"]);
            var sessao = Guid.NewGuid().ToString("N");
            await _api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(sessao, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));
            var pedido = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/entregas/{c.Entrega.PublicId}/fluxos/{c.Fluxo.PublicId}/atalho")
            {
                Content = new StringContent("""{"ordenadoPor":"Diretoria","motivo":"ordem da diretoria para o hotfix","aceitarBloqueantes":false}""", Encoding.UTF8, "application/json")
            };
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            return await _api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false }).SendAsync(pedido, Ct);
        }

        private async Task<(string? Sha, EtapaFluxoEntity Qa, int Deploys)> EstadoAsync(CenarioDePipeline c)
        {
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            var sha = await ctx.Set<FluxoEntity>().Where(f => f.Id == c.Fluxo.Id).Select(f => f.Sha).SingleAsync(Ct);
            var qa = await ctx.Set<EtapaFluxoEntity>().SingleAsync(e => e.FluxoId == c.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct);
            var deploys = await ctx.Set<DeployEntity>().CountAsync(d => d.EtapaFluxoId == qa.Id, Ct);
            return (sha, qa, deploys);
        }

        [Fact, DisplayName("E4 review r11: esteira-abrir do qa com a Etapa qa pulada pelo Atalho é 409 pipeline.etapa-pulada e não registra Artefato, Deploy nem muda a Etapa")]
        public async Task QaPulada_Recusa()
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            (await AtalhoAsync(c)).StatusCode.Should().Be(HttpStatusCode.OK);

            var r = await AbrirAsync(c);

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!["errors"]![0]!["code"]!.GetValue<string>().Should().Be("pipeline.etapa-pulada");
            var (sha, qa, deploys) = await EstadoAsync(c);
            (sha, qa.Estado, qa.PipelineGitLabId, deploys).Should().Be((null, EstadoEtapa.Pulada, null, 0));
        }

        [Fact, DisplayName("E4 review r11: corrida esteira-abrir x Atalho (barreira): nunca 500 e nunca Artefato registrado com o qa pulado")]
        public async Task Corrida_AbrirXAtalho()
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            _barreira = new Barrier(2);
            HttpResponseMessage abrir, atalho;
            try
            {
                var feitos = await Task.WhenAll(Task.Run(() => AbrirAsync(c), Ct), Task.Run(() => AtalhoAsync(c), Ct));
                (abrir, atalho) = (feitos[0], feitos[1]);
            }
            finally
            {
                _barreira = null;
            }

            ((int)abrir.StatusCode).Should().BeLessThan(500);
            ((int)atalho.StatusCode).Should().BeLessThan(500);
            var (sha, qa, _) = await EstadoAsync(c);
            (sha is not null && qa.Estado == EstadoEtapa.Pulada).Should().BeFalse("Artefato registrado com o qa pulado é a pipeline órfã que o fail-closed existe para impedir");
            (abrir.IsSuccessStatusCode && atalho.IsSuccessStatusCode).Should().BeFalse("só uma das duas grava a Etapa qa");
        }
    }
}
