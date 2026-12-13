using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Analises.Gate;
using Esteira.Application.Analises.Resultado;
using Esteira.Application.Entregas;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Data.Analises;
using Esteira.Data.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Data.Excecoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace Esteira.Integration.Tests.Pipeline
{
    // E5.4, criterio 5 (PostgreSQL real, barreira): dois `esteira-resultado` com insumos novos no mesmo Fluxo ao mesmo tempo.
    // Os dois tentam criar o InsumoDasNotas; o indice unico em FluxoId derruba um, que refaz como substituicao. Sem erro, uma linha so.
    [Trait("Fatia", "E5")]
    public sealed class ResultadoNotasConcorrenteE5Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const long Pipeline = 111;

        private sealed class UnitOfWorkComBarreira(IUnitOfWork inner, Barrier barreira) : IUnitOfWork
        {
            private int _esperou;
            public Task BeginTransactionAsync() => inner.BeginTransactionAsync();
            public Task CommitAsync() => inner.CommitAsync();
            public Task RollbackAsync() => inner.RollbackAsync();
            public void DescartarRastreamento() => inner.DescartarRastreamento();
            public void Descartar(params object[] entidades) => inner.Descartar(entidades);
            public Task<int> SaveChangesAsync()
            {
                if (Interlocked.Exchange(ref _esperou, 1) == 0)
                    barreira.SignalAndWait(TimeSpan.FromSeconds(30));
                return inner.SaveChangesAsync();
            }
        }

        private sealed class Opcoes : IOpcoesDaEntrega, IOpcoesDaOrquestracao
        {
            public bool E1bLigada => true;
            public bool E4Ligada => true;
            public bool E5Ligada => true;
        }

        private async Task<Esteira.Domain.Common.Resultados.Result<GateResposta>> ResultadoAsync(CenarioDePipeline c, Barrier barreira, string caminhoDoEndpoint)
        {
            await using var escrita = ContextoDoCadastro.Novo(infra);
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var opcoes = new Opcoes();
            var handler = new RegistrarResultadoHandler(
                new ProjetoPorCaminhoQuery(leitura), new EntregaRepositorio(escrita), new ProjetoRepositorio(escrita), new AplicacaoRepositorio(escrita),
                new AnaliseRepositorio(escrita), new ExcecoesVigentesQuery(leitura, TimeProvider.System), new UnitOfWorkComBarreira(new UnitOfWork(escrita), barreira),
                TimeProvider.System, opcoes: opcoes, insumos: new InsumoDasNotasRepositorio(escrita), orquestracao: opcoes);
            var notas = new GateNotasCorpo([new GateEndpointCorpo("GET", caminhoDoEndpoint, "adicionado", null)], [], []);
            var corpo = new GateCorpo("fluxo", "qa", c.Entrega.PublicId.ToString(), c.Fluxo.PublicId.ToString(), CenarioDePipeline.Sha, c.Caminho,
                Pipeline.ToString(), [new GateAnaliseCorpo("smoke", "ferramenta", "deploy", "aprovado", "k8s-a", null, [])], notas);
            return await handler.ExecutarAsync(c.Caminho, corpo, Ct);
        }

        [Fact, DisplayName("5: dois resultados com insumos simultaneos: sem erro, um insumo so e ele e o de um dos dois (ultima gravacao vence)")]
        public async Task InsumosSimultaneos_UmaLinha()
        {
            for (var rodada = 0; rodada < 4; rodada++)
            {
                using var barreira = new Barrier(2);
                var c = await CenarioDePipeline.CriarAsync(infra);
                await using (var ctx = ContextoDoCadastro.Novo(infra))
                {
                    var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
                    fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                    fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(Pipeline, DateTime.UtcNow.AddMinutes(-10)).IsSuccess.Should().BeTrue();
                    await ctx.SaveChangesAsync(Ct);
                }

                var r = await Task.WhenAll(Task.Run(() => ResultadoAsync(c, barreira, "/a"), Ct), Task.Run(() => ResultadoAsync(c, barreira, "/b"), Ct));

                r.Should().OnlyContain(x => x.IsSuccess, $"rodada {rodada}");
                await using var verifica = ContextoDoCadastro.Novo(infra);
                var insumos = await verifica.Set<InsumoDasNotasEntity>().AsNoTracking().Where(i => i.FluxoId == c.Fluxo.Id).ToListAsync(Ct);
                insumos.Should().ContainSingle($"rodada {rodada}");
                insumos[0].Endpoints.Single().Caminho.Should().BeOneOf("/a", "/b");
            }
        }
    }
}
