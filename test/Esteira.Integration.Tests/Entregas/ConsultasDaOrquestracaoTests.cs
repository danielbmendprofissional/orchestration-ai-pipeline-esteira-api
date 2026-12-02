using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E4.4 (critérios 11 e 17): as consultas da orquestração e o repositório de Deploy no PostgreSQL real.
    [Trait("Fatia", "E4")]
    public class ConsultasDaOrquestracaoTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("11: lista a Entrega aberta com Fluxos e Etapas só quando há Fluxo vivo do Projeto com Id menor; Superado some")]
        public async Task ListaFluxosAnterioresVivos()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var projeto = c.Projetos[0].Id;
            var fluxo = c.Fluxo().Id;

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var consultas = new ConsultasDaOrquestracao(ctx);
                var achadas = await consultas.ListarEntregasAbertasComFluxosAnterioresAsync(projeto, fluxo + 1, Ct);
                var entrega = achadas.Should().ContainSingle(e => e.Id == c.Entrega.Id).Subject;
                entrega.Fluxos.Single().Etapas.Should().HaveCount(4);

                (await consultas.ListarEntregasAbertasComFluxosAnterioresAsync(projeto, fluxo, Ct)).Should().NotContain(e => e.Id == c.Entrega.Id);

                entrega.Fluxos.Single().Superar(fluxo + 1, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var depois = ContextoDoCadastro.Novo(infra);
            (await new ConsultasDaOrquestracao(depois).ListarEntregasAbertasComFluxosAnterioresAsync(projeto, fluxo + 1, Ct))
                .Should().NotContain(e => e.Id == c.Entrega.Id);
        }

        [Fact, DisplayName("11: ObterAbertaPorDoFluxo devolve quem abriu a Entrega; Fluxo inexistente, nulo")]
        public async Task QuemAbriu()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);

            await using var ctx = ContextoDoCadastro.Novo(infra);
            var consultas = new ConsultasDaOrquestracao(ctx);
            (await consultas.ObterAbertaPorDoFluxoAsync(c.Fluxo().Id, Ct)).Should().Be(c.Pessoa.Id);
            (await consultas.ObterAbertaPorDoFluxoAsync(long.MaxValue, Ct)).Should().BeNull();
        }

        [Fact, DisplayName("23: ObterFluxoParado acha Fluxo vivo com hml/prd falhou ou bloqueada do Projeto; qa falhou, Fluxo Superado e outro Projeto não contam")]
        public async Task FluxoParado()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var projeto = c.Projetos[0].Id;
            var fluxo = c.Fluxo();

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var consultas = new ConsultasDaOrquestracao(ctx);
                (await consultas.ObterFluxoParadoAsync([projeto], Ct)).Should().BeNull();

                // qa falhou não trava (a regra é do hml e da produção).
                var vivo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(fluxo.PublicId, Ct))!;
                vivo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(1, CenarioDeEntrega.T0).IsSuccess.Should().BeTrue();
                vivo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("failed", CenarioDeEntrega.T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
                (await consultas.ObterFluxoParadoAsync([projeto], Ct)).Should().BeNull();

                // hml falhou trava.
                vivo.Etapa(EtapaDoFluxo.Hml).IniciarExecucao(2, CenarioDeEntrega.T0.AddMinutes(2)).IsSuccess.Should().BeTrue();
                vivo.Etapa(EtapaDoFluxo.Hml).AplicarStatusDaPipeline("failed", CenarioDeEntrega.T0.AddMinutes(3)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
                var parado = await consultas.ObterFluxoParadoAsync([projeto], Ct);
                parado.Should().NotBeNull();
                (parado!.FluxoPublicId, parado.EntregaPublicId, parado.ProjetoId, parado.Ambiente, parado.Estado)
                    .Should().Be((vivo.PublicId, c.Entrega.PublicId, projeto, AmbienteDeploy.Hml, EstadoEtapa.Falhou));
                (await consultas.ObterFluxoParadoAsync([projeto + 1000], Ct)).Should().BeNull();

                // Superado deixa de contar.
                vivo.Superar(vivo.Id + 1, CenarioDeEntrega.T0.AddMinutes(4)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
                (await consultas.ObterFluxoParadoAsync([projeto], Ct)).Should().BeNull();
            }
        }

        [Fact, DisplayName("17: o Deploy por Destino grava e é achado por Etapa+Destino")]
        public async Task DeployRoundtrip()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var etapa = c.Fluxo().Etapa(EtapaDoFluxo.Qa);

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                await new DeployRepositorio(ctx).AdicionarAsync(DeployEntity.Criar(etapa.Id, "local", 1, CenarioDeEntrega.T0).Value, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var deploy = await new DeployRepositorio(leitura).ObterAsync(etapa.Id, "local", Ct);
            (deploy!.Estado, deploy.Ordem).Should().Be((EstadoDeploy.Executando, 1));
            (await new DeployRepositorio(leitura).ObterAsync(etapa.Id, "aws", Ct)).Should().BeNull();
        }
    }
}
