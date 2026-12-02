using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E4.8 (critérios 26 e 27) no PostgreSQL real: a evidência de que o qa chegou a um deploy (Deploy concluído) para o Reexecutar
    // (TemDeployConcluidoAsync) e o que a leitura da Entrega entrega sobre o qa de quem superou (QaDosSuperadores).
    [Trait("Fatia", "E4")]
    public class EvidenciaDeDeployNoQaE4Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime T0 = CenarioDeEntrega.T0;

        private async Task<long> QaIdAsync(FluxoEntity fluxo)
        {
            await using var ctx = ContextoDoCadastro.NovoLeitura(infra);
            return await ctx.Set<EtapaFluxoEntity>().Where(e => e.FluxoId == fluxo.Id && e.Etapa == EtapaDoFluxo.Qa).Select(e => e.Id).SingleAsync(Ct);
        }

        private async Task DeployAsync(long etapaId, string destino, string? status)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var d = DeployEntity.Criar(etapaId, destino, 0, T0).Value!;
            if (status is not null)
                d.AplicarStatusDaPipeline(status, 99, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
            ctx.Add(d);
            await ctx.SaveChangesAsync(Ct);
        }

        [Fact, DisplayName("27: TemDeployConcluido: true só com Deploy concluído da Etapa; executando, falhou ou sem Deploy, e Deploy de outro Fluxo, não contam")]
        public async Task TemDeployConcluido()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, projetos: 3);
            var (a, b, d) = (await QaIdAsync(c.Fluxo(0)), await QaIdAsync(c.Fluxo(1)), await QaIdAsync(c.Fluxo(2)));
            await DeployAsync(a, "cluster-a", "success");
            await DeployAsync(a, "cluster-b", null);
            await DeployAsync(b, "cluster-a", null);          // só executando
            await DeployAsync(d, "cluster-a", "failed");       // falhou

            await using var ctx = ContextoDoCadastro.Novo(infra);
            var consultas = new ConsultasDaOrquestracao(ctx);
            (await consultas.TemDeployConcluidoAsync(a, Ct)).Should().BeTrue();
            (await consultas.TemDeployConcluidoAsync(b, Ct)).Should().BeFalse();
            (await consultas.TemDeployConcluidoAsync(d, Ct)).Should().BeFalse();
            (await consultas.TemDeployConcluidoAsync(long.MaxValue, Ct)).Should().BeFalse();
        }

        [Fact, DisplayName("26: EntregaQuery preenche QaDosSuperadores com estado e Deploy concluído do qa do superador, na mesma Entrega e em outra")]
        public async Task QaDosSuperadores()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, projetos: 2);
            var outra = await CenarioDeEntrega.CriarAsync(infra);
            var (superado, superadorMesma, superadorOutra) = (c.Fluxo(0), c.Fluxo(1), outra.Fluxo());
            var qaMesma = await QaIdAsync(superadorMesma);
            await DeployAsync(qaMesma, "cluster-a", "success");   // superador da mesma Entrega: com Deploy concluído
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                // o superador de outra Entrega fica com o qa falhou, sem Deploy concluído
                var fora = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(superadorOutra.PublicId, Ct))!;
                fora.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(7, T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                fora.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("failed", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
                var velho = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(superado.PublicId, Ct))!;
                velho.Superar(superadorMesma.Id, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
            // Um segundo Entrega com Fluxo Superado por um Fluxo de OUTRA Entrega.
            var terceira = await CenarioDeEntrega.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var f = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(terceira.Fluxo().PublicId, Ct))!;
                f.Superar(superadorOutra.Id, T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var query = new EntregaQuery(leitura);
            var daMesma = (await query.ObterAsync(c.Entrega.PublicId, Ct))!.Orquestracao!.QaDosSuperadores!;
            var daOutra = (await query.ObterAsync(terceira.Entrega.PublicId, Ct))!.Orquestracao!.QaDosSuperadores!;

            daMesma.Should().ContainKey(superadorMesma.Id);
            daMesma[superadorMesma.Id].TemDeployConcluido.Should().BeTrue();
            daMesma[superadorMesma.Id].Estado.Should().Be(EstadoEtapa.NaoIniciado);
            daOutra.Should().ContainKey(superadorOutra.Id);
            daOutra[superadorOutra.Id].Should().Be(new QaDoSuperador(EstadoEtapa.Falhou, false));
        }

        [Fact, DisplayName("E4 review r9: QaPuladoNoBanco relê a Etapa qa no banco: false até o Atalho gravar, true depois; hml pulada não conta")]
        public async Task QaPuladoNoBanco()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var fluxo = c.Fluxo();
            await using (var ctx = ContextoDoCadastro.Novo(infra))
                (await new EntregaRepositorio(ctx).QaPuladoNoBancoAsync(fluxo.Id, Ct)).Should().BeFalse();

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var f = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(fluxo.PublicId, Ct))!;
                f.Etapa(EtapaDoFluxo.Hml).Pular("Chefe", "incidente", T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
            await using (var ctx = ContextoDoCadastro.Novo(infra))
                (await new EntregaRepositorio(ctx).QaPuladoNoBancoAsync(fluxo.Id, Ct)).Should().BeFalse();

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var f = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(fluxo.PublicId, Ct))!;
                f.Etapa(EtapaDoFluxo.Qa).Pular("Chefe", "incidente", T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
            await using (var ctx = ContextoDoCadastro.Novo(infra))
                (await new EntregaRepositorio(ctx).QaPuladoNoBancoAsync(fluxo.Id, Ct)).Should().BeTrue();
        }
    }
}
