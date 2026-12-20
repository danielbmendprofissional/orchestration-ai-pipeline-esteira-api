using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;

namespace Esteira.Integration.Tests.Entregas
{
    // E6.7 (critério 22): PostgreSQL real. A Abertura lê o Projeto com rollback não encerrado e as Fatias canceladas com `reverter`.
    [Trait("Fatia", "E6")]
    public class AberturaQueryE6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private const string Motivo = "motivo de teste do cancelamento";

        [Fact, DisplayName("22: ListarProjetosEmRollbackAsync devolve só o Projeto com rollback aberto da Aplicação")]
        public async Task ProjetoEmRollback()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 2, "B2");
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                await new RollbackRepositorio(ctx).AdicionarAsync(
                    RollbackDoProjetoEntity.Pedir(c.Projetos[0].Id, c.Entrega.Id, c.Fluxo().Id, c.Fluxo().Id, new string('a', 40), Motivo, "s", "n", CenarioDeEntrega.T0).Value, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            var query = new AberturaQuery(leitura);
            (await query.ListarProjetosEmRollbackAsync(c.Aplicacao.PublicId, Ct)).Should().Equal(c.Projetos[0].PublicId);
            (await query.ListarProjetosEmRollbackAsync(Guid.NewGuid(), Ct)).Should().BeEmpty();
        }

        [Fact, DisplayName("22: ListarFatiasALimparAsync devolve só as Fatias canceladas com destino reverter")]
        public async Task FatiaALimpar()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2", "B3");
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var repo = new CancelamentoDeFatiaRepositorio(ctx);
                await repo.AdicionarAsync(CancelamentoDeFatiaEntity.Criar(c.Aplicacao.Id, "B2", c.Fluxo().Id, DestinoDoCodigo.Reverter, Motivo, "s", "n", CenarioDeEntrega.T0).Value, Ct);
                await repo.AdicionarAsync(CancelamentoDeFatiaEntity.Criar(c.Aplicacao.Id, "B3", c.Fluxo().Id, DestinoDoCodigo.Absorver, Motivo, "s", "n", CenarioDeEntrega.T0).Value, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var leitura = ContextoDoCadastro.NovoLeitura(infra);
            (await new AberturaQuery(leitura).ListarFatiasALimparAsync(c.Aplicacao.PublicId, Ct)).Should().Equal("B2");
        }
    }
}
