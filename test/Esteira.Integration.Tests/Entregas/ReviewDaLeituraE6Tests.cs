using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Data.Fatias;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;

namespace Esteira.Integration.Tests.Entregas
{
    // E6 review: PostgreSQL real. Fatia de Fluxo cancelado ou revertido sem produção volta a Pronta para Entrega; o Fluxo vigente em produção
    // ignora revertido e cancelado; a leitura da Entrega traz os Fluxos de todos os Projetos e as dependências da Aplicação.
    [Trait("Fatia", "E6")]
    public class ReviewDaLeituraE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Motivo = "o negócio não quer mais essa entrega";
        private static readonly DateTime T0 = CenarioDeEntrega.T0;

        private async Task AlterarAsync(CenarioDeEntrega c, Action<FluxoEntity> alterar)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var entrega = (await new EntregaRepositorio(ctx).ObterPorPublicIdAsync(c.Entrega.PublicId, Ct))!;
            alterar(entrega.Fluxos.Single(f => f.Id == c.Fluxo().Id));
            await ctx.SaveChangesAsync(Ct);
        }

        private static void Prd(FluxoEntity f, string status)
        {
            f.RegistrarSha(new string('a', 40));
            f.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(1, T0.AddMinutes(1));
            f.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline(status, T0.AddMinutes(2));
        }

        private async Task<IReadOnlyDictionary<string, Guid>> FatiasEmEntregaAsync(CenarioDeEntrega c)
        {
            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            return await new EntregasDasFatiasQuery(leitura).ListarAsync(c.Aplicacao.PublicId, Ct);
        }

        [Fact, DisplayName("3: Fatia de Fluxo cancelado deixa de estar em Entrega (absorver a devolve a Pronta para Entrega)")]
        public async Task FluxoCanceladoLiberaAFatia()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            (await FatiasEmEntregaAsync(c)).Should().ContainKey("B2");

            await AlterarAsync(c, f => f.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0.AddMinutes(5)).IsSuccess.Should().BeTrue());

            (await FatiasEmEntregaAsync(c)).Should().NotContainKey("B2");
        }

        [Fact, DisplayName("6: Fluxo revertido com a prd que falhou libera a Fatia; revertido com a prd concluida a mantém em Entrega")]
        public async Task RevertidoSemProducao()
        {
            var falhou = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            await AlterarAsync(falhou, f => { Prd(f, "failed"); f.RegistrarReversao(1, T0.AddMinutes(5)).IsSuccess.Should().BeTrue(); });
            var concluiu = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            await AlterarAsync(concluiu, f => { Prd(f, "success"); f.RegistrarReversao(1, T0.AddMinutes(5)).IsSuccess.Should().BeTrue(); });

            (await FatiasEmEntregaAsync(falhou)).Should().NotContainKey("B2");
            (await FatiasEmEntregaAsync(concluiu)).Should().ContainKey("B2");
        }

        [Fact, DisplayName("8: ObterFluxoVigenteEmProducaoAsync ignora o Fluxo revertido")]
        public async Task VigenteIgnoraRevertido()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            await AlterarAsync(c, f => Prd(f, "success"));
            await using (var leitura = ContextoDoCadastro.Novo(infra))
                (await new LiberacaoRepositorio(leitura).ObterFluxoVigenteEmProducaoAsync(c.Projetos[0].Id, Ct))!.FluxoId.Should().Be(c.Fluxo().Id);

            await AlterarAsync(c, f => f.RegistrarReversao(1, T0.AddMinutes(5)).IsSuccess.Should().BeTrue());

            await using var depois = ContextoDoCadastro.Novo(infra);
            (await new LiberacaoRepositorio(depois).ObterFluxoVigenteEmProducaoAsync(c.Projetos[0].Id, Ct)).Should().BeNull();
        }

        [Fact, DisplayName("8: ObterFluxoVigenteEmProducaoAsync ignora o Fluxo cancelado")]
        public async Task VigenteIgnoraCancelado()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            await AlterarAsync(c, f => f.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", T0.AddMinutes(5)).IsSuccess.Should().BeTrue());
            // A prd concluida de um Fluxo cancelado não nasce pelo domínio: grava direto, só para provar o filtro da consulta.
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var etapa = ctx.Set<EtapaFluxoEntity>().Single(e => e.FluxoId == c.Fluxo().Id && e.Etapa == EtapaDoFluxo.Prd);
                ctx.Entry(etapa).Property(nameof(EtapaFluxoEntity.Estado)).CurrentValue = EstadoEtapa.Concluido;
                ctx.Entry(await ctx.Set<FluxoEntity>().FindAsync([c.Fluxo().Id], Ct)).Property(nameof(FluxoEntity.Sha)).CurrentValue = new string('a', 40);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            (await new LiberacaoRepositorio(leitura).ObterFluxoVigenteEmProducaoAsync(c.Projetos[0].Id, Ct)).Should().BeNull();
        }

        [Fact, DisplayName("5/7: a leitura da Entrega traz os Fluxos de todas as Entregas dos Projetos e as dependências da Aplicação")]
        public async Task LeituraTrazFluxosEDependencias()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 2, "B2");
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                ctx.Add(DependenciaProjetoEntity.Criar(c.Projetos[1].Id, c.Projetos[0].Id).Value);
                // Fluxo anterior do primeiro Projeto, em outra Entrega.
                var outra = EntregaEntity.Abrir(c.Aplicacao, c.Pessoa,
                    [new FluxoDaEntrega(c.Projetos[0], true, TipoMudanca.Minor, [new FatiaDaEntrega("A1", false)])], T0.AddDays(-1)).Value;
                Prd(outra.Fluxos[0], "success");
                await new EntregaRepositorio(ctx).AdicionarAsync(outra, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var r = (await new EntregaQuery(leitura).ObterAsync(c.Entrega.PublicId, Ct))!;

            r.FluxosDosProjetos!.Count.Should().Be(3);
            r.FluxosDosProjetos.Should().OnlyContain(f => f.Etapas.Count > 0 && f.Fatias.Count > 0);
            r.Dependencias.Should().Equal([(c.Projetos[1].Id, c.Projetos[0].Id)]);
        }
    }
}
