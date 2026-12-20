using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.2 (critérios 3 e 4): PostgreSQL real. CancelamentoDeFatia aberto só com `reverter`; desvincular move o Fluxo para uma Entrega nova gravada.
    [Trait("Fatia", "E6")]
    public class CancelamentoPersistenciaE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Motivo = "o negócio não quer mais essa entrega";

        [Fact, DisplayName("3: CodigosAbertosAsync devolve só as Fatias com destino reverter, na Aplicação do cancelamento")]
        public async Task SoReverterFicaAberto()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2", "B3");
            var fluxoId = c.Fluxo().Id;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var repo = new CancelamentoDeFatiaRepositorio(ctx);
                await repo.AdicionarAsync(CancelamentoDeFatiaEntity.Criar(c.Aplicacao.Id, "B2", fluxoId, DestinoDoCodigo.Reverter, Motivo, "s", "n", CenarioDeEntrega.T0).Value, Ct);
                await repo.AdicionarAsync(CancelamentoDeFatiaEntity.Criar(c.Aplicacao.Id, "B3", fluxoId, DestinoDoCodigo.Absorver, Motivo, "s", "n", CenarioDeEntrega.T0).Value, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var abertos = await new CancelamentoDeFatiaRepositorio(leitura).CodigosAbertosAsync(c.Aplicacao.Id, ["B2", "B3", "B9"], Ct);
            abertos.Should().Equal("B2");
            (await new CancelamentoDeFatiaRepositorio(leitura).CodigosAbertosAsync(c.Aplicacao.Id + 999, ["B2"], Ct)).Should().BeEmpty();
        }

        [Fact, DisplayName("4: desvincular grava a Entrega nova com o Fluxo que ficou (Etapas intactas) e guarda de onde ele saiu; a original fica Cancelada")]
        public async Task DesvincularGrava()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 2, "B2");
            var (cancelado, fica) = (c.Fluxo(0), c.Fluxo(1));
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var repo = new EntregaRepositorio(ctx);
                var entrega = (await repo.ObterPorPublicIdAsync(c.Entrega.PublicId, Ct))!;
                var fluxoCancelado = entrega.Fluxos.Single(f => f.Id == cancelado.Id);
                var fluxoQueFica = entrega.Fluxos.Single(f => f.Id == fica.Id);
                fluxoCancelado.Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", CenarioDeEntrega.T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                var nova = entrega.Desvincular([fluxoQueFica]);
                await repo.AdicionarAsync(nova, Ct);
                repo.Tocar(entrega);
                entrega.EncerrarSeCancelada().Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var fluxo = await leitura.Set<FluxoEntity>().AsNoTracking().SingleAsync(f => f.Id == fica.Id, Ct);
            var original = await leitura.Set<EntregaEntity>().AsNoTracking().Include(e => e.Fluxos).SingleAsync(e => e.Id == c.Entrega.Id, Ct);
            var nova2 = await leitura.Set<EntregaEntity>().AsNoTracking().Include(e => e.Fluxos).SingleAsync(e => e.Id == fluxo.EntregaId, Ct);
            fluxo.EntregaId.Should().NotBe(c.Entrega.Id);
            fluxo.DesvinculadaDeEntregaId.Should().Be(c.Entrega.Id);
            (nova2.AplicacaoId, nova2.AbertaPorPessoaId, nova2.Situacao).Should().Be((c.Aplicacao.Id, c.Pessoa.Id, SituacaoEntrega.Aberta));
            nova2.Fluxos.Select(f => f.Id).Should().Equal(fica.Id);
            original.Situacao.Should().Be(SituacaoEntrega.Cancelada);
            original.Fluxos.Select(f => f.Id).Should().Equal(cancelado.Id);
        }

        [Fact, DisplayName("4: desvincular grava a Entrega nova e a Liberação da Fatia do Fluxo que ficou passa a apontar para ela (a da Entrega original segue lá)")]
        public async Task DesvincularMoveALiberacaoDoQueFica()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 2, "B2");
            var (cancelado, fica) = (c.Fluxo(0), c.Fluxo(1));
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var liberacoes = new LiberacaoRepositorio(ctx);
                await liberacoes.AdicionarAsync(LiberacaoDaFatiaEntity.Criar(c.Aplicacao.Id, c.Entrega.Id, "B2", false, CenarioDeEntrega.T0), Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            long novaId;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var repo = new EntregaRepositorio(ctx);
                var entrega = (await repo.ObterPorPublicIdAsync(c.Entrega.PublicId, Ct))!;
                entrega.Fluxos.Single(f => f.Id == cancelado.Id).Cancelar(DestinoDoCodigo.Absorver, Motivo, "s", "n", CenarioDeEntrega.T0.AddMinutes(1)).IsSuccess.Should().BeTrue();
                var nova = entrega.Desvincular([entrega.Fluxos.Single(f => f.Id == fica.Id)]);
                await repo.AdicionarAsync(nova, Ct);
                await ctx.SaveChangesAsync(Ct);
                novaId = nova.Id;
                novaId.Should().BeGreaterThan(0);
                foreach (var l in await new LiberacaoRepositorio(ctx).ListarDaEntregaAsync(entrega.Id, Ct))
                    l.PassarParaEntrega(nova.Id);
                repo.Tocar(entrega);
                entrega.EncerrarSeCancelada().Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.Novo(infra);
            (await leitura.Set<LiberacaoDaFatiaEntity>().AsNoTracking().SingleAsync(l => l.AplicacaoId == c.Aplicacao.Id && l.CodigoFatia == "B2", Ct))
                .EntregaId.Should().Be(novaId);
        }
    }
}
