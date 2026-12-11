using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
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
    // E3.2 na borda HTTP (critérios 1, 4, 15 e flag): PostgreSQL real, sessão simulada. As corridas seguram as duas requisições
    // depois de lerem a Entrega e antes de gravarem; o perdedor cai no token de concorrência (xmin) da Etapa.
    [Trait("Fatia", "E3")]
    public sealed class AprovacoesHttpTests : IClassFixture<ApiDeTeste>
    {
        private sealed class RepositorioComGancho(IEntregaRepositorio interno, GanchoDeLeitura gancho) : IEntregaRepositorio
        {
            public async Task<EntregaEntity?> ObterPorPublicIdAsync(Guid entregaPublicId, CancellationToken cancellationToken = default)
            {
                var entrega = await interno.ObterPorPublicIdAsync(entregaPublicId, cancellationToken);
                await gancho.AposLerAsync(cancellationToken);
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

        private sealed class GanchoDeLeitura
        {
            private volatile Barrier? _barreira;
            private volatile Func<Task>? _acao;

            public void Barreira(int participantes) => _barreira = new Barrier(participantes);

            // Roda uma vez, depois que a requisição leu a Entrega (o que o webhook ou o esteira-abrir faria no meio).
            public void Acao(Func<Task> acao) => _acao = acao;

            public async Task AposLerAsync(CancellationToken ct)
            {
                var b = _barreira;
                if (b is not null && !b.SignalAndWait(TimeSpan.FromSeconds(30), ct))
                    throw new TimeoutException("A outra requisição não chegou à barreira.");
                var a = Interlocked.Exchange(ref _acao, null);
                if (a is not null)
                    await a();
            }
        }

        private readonly InfraestruturaFixture _infra;
        private readonly GanchoDeLeitura _gancho = new();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public AprovacoesHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string e3) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", e3);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IEntregaRepositorio>();
                s.AddScoped<IEntregaRepositorio>(sp => new RepositorioComGancho(new EntregaRepositorio(sp.GetRequiredService<EsteiraContext>()), _gancho));
            });
        });

        private sealed record Cena(ExcecoesHttp.Cenario C, string Aprovador, string Aprovador2);

        // Aplicação com Entrega (aberta por outra pessoa), dois Aprovadores técnicos com Pessoa registrada e a Etapa qa em aguardando-aprovacao.
        private async Task<Cena> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var (a1, a2) = ($"sub-a1-{Guid.NewGuid():N}", $"sub-a2-{Guid.NewGuid():N}");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            foreach (var sub in new[] { a1, a2 })
            {
                ctx.Add(PessoaEntity.Criar(sub, "Aprovadora", $"{sub}@x.com", Agora));
                ctx.Add(PapelAplicacaoEntity.Criar(c.Id, sub, PapelAplicacao.AprovadorTecnico));
            }
            await ctx.SaveChangesAsync(Ct);

            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            qa.IniciarExecucao(5000, Agora.AddMinutes(-5));
            qa.AplicarStatusDaPipeline("success", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            return new Cena(c, a1, a2);
        }

        private static string Url(Cena c, string acao, string etapa = "qa")
            => $"/api/v1/entregas/{c.C.Pipeline.Entrega.PublicId}/fluxos/{c.C.Pipeline.Fluxo.PublicId}/etapas/{etapa}/{acao}";

        private Task<HttpResponseMessage> PostAsync(WebApplicationFactory<Program> api, string sessao, string url, object? corpo = null)
            => EnviarAsync(api, HttpMethod.Post, url, sessao, corpo ?? new { });

        private async Task<EtapaFluxoEntity> QaAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.FluxoId == c.C.Pipeline.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct);
        }

        [Fact, DisplayName("1: Aprovador técnico aprova o qa pela rota: 200, concluido, quem decidiu gravado e auditoria Aprovacao")]
        public async Task Aprova()
        {
            var c = await CenaAsync();

            var r = await PostAsync(_ligada, await SessaoAsync(_ligada, c.Aprovador), Url(c, "aprovar"));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var j = await JsonAsync(r);
            (j["etapa"]!.GetValue<string>(), j["estado"]!.GetValue<string>()).Should().Be(("qa", "concluido"));
            var qa = await QaAsync(c);
            (qa.Estado, qa.DecididaPorSub, qa.Autoaprovacao).Should().Be((EstadoEtapa.Concluido, c.Aprovador, false));
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking().CountAsync(a => a.EntidadePublicId == qa.PublicId && a.Categoria == CategoriaAuditoria.Aprovacao, Ct))
                .Should().Be(1);
        }

        [Fact, DisplayName("4: reprovar sem motivo: 422 aprovacao.corpo-invalido e a Etapa segue aguardando-aprovacao")]
        public async Task ReprovarSemMotivo()
        {
            var c = await CenaAsync();

            var r = await PostAsync(_ligada, await SessaoAsync(_ligada, c.Aprovador), Url(c, "reprovar"), new { motivo = "curto" });

            r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(r)).Should().Be("aprovacao.corpo-invalido");
            (await QaAsync(c)).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Fact, DisplayName("17: Features:E3 desligada: 404 nas três rotas")]
        public async Task FlagDesligada()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_desligada, c.Aprovador);

            foreach (var url in new[] { Url(c, "aprovar"), Url(c, "reprovar"), Url(c, "confirmar", "prd") })
                (await PostAsync(_desligada, sessao, url, new { motivo = new string('m', 20) })).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await QaAsync(c)).Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
        }

        [Theory, DisplayName("15: duas decisões simultâneas na mesma Etapa: uma 200 e a outra 409 aprovacao.estado-invalido, nunca 500")]
        [InlineData("aprovar", "reprovar")]
        [InlineData("aprovar", "aprovar")]
        public async Task CorridaDeDecisoes(string primeira, string segunda)
        {
            var c = await CenaAsync();
            var motivo = new { motivo = new string('m', 20) };
            var s1 = await SessaoAsync(_ligada, c.Aprovador);
            var s2 = await SessaoAsync(_ligada, c.Aprovador2);
            _gancho.Barreira(2);

            var rs = await Task.WhenAll(PostAsync(_ligada, s1, Url(c, primeira), motivo), PostAsync(_ligada, s2, Url(c, segunda), motivo));

            rs.Select(r => (int)r.StatusCode).Order().Should().Equal(200, 409);
            var perdedora = rs.Single(r => r.StatusCode == HttpStatusCode.Conflict);
            (await CodigoAsync(perdedora)).Should().Be("aprovacao.estado-invalido");
            (await QaAsync(c)).Estado.Should().BeOneOf(EstadoEtapa.Concluido, EstadoEtapa.Reprovada);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var qa = await QaAsync(c);
            (await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking().CountAsync(a => a.EntidadePublicId == qa.PublicId && a.Categoria == CategoriaAuditoria.Aprovacao, Ct))
                .Should().Be(1);
        }

        [Fact, DisplayName("15: decisão × esteira-abrir/webhook que grava a mesma Etapa no meio: 409 aprovacao.estado-invalido, nunca 500, e o vencedor fica")]
        public async Task CorridaComEsteiraAbrir()
        {
            var c = await CenaAsync();
            _gancho.Acao(async () =>
            {
                await using var ctx = ContextoDoCadastro.Novo(_infra);
                var etapa = await ctx.Set<EtapaFluxoEntity>().SingleAsync(e => e.FluxoId == c.C.Pipeline.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct);
                etapa.IniciarExecucao(5001, DateTime.UtcNow).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            });

            var r = await PostAsync(_ligada, await SessaoAsync(_ligada, c.Aprovador), Url(c, "aprovar"));

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(r)).Should().Be("aprovacao.estado-invalido");
            (await QaAsync(c)).Estado.Should().Be(EstadoEtapa.Executando);
        }
    }
}
