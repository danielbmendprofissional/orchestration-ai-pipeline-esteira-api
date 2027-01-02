using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;

namespace Esteira.Integration.Tests.Entregas
{
    // PostgreSQL real: o rollback concluído libera o Projeto (o índice aceita outro), mas segue avisando a Abertura.
    [Trait("Fatia", "E6")]
    public class RollbackConcluidoNaoTravaTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static string Sha(char c) => new(c, 40);

        [Fact, DisplayName("Concluído não trava: fora de em-rollback, no aviso da Abertura, e um rollback novo entra e passa à frente")]
        public async Task ConcluidoAvisaENaoTrava()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra, 1, "B2");
            var (projetoId, fluxoId) = (c.Projetos[0].Id, c.Fluxo().Id);
            RollbackDoProjetoEntity Pedir(string motivo) => RollbackDoProjetoEntity.Pedir(
                projetoId, c.Entrega.Id, fluxoId, fluxoId, Sha('a'), motivo, "s", "Beltrano", CenarioDeEntrega.T0).Value;

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var primeiro = Pedir("o primeiro rollback");
                primeiro.Iniciar(CenarioDeEntrega.T0);
                primeiro.Concluir(CenarioDeEntrega.T0);
                await new RollbackRepositorio(ctx).AdicionarAsync(primeiro, Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using (var leitura = ContextoDoCadastro.NovoLeitura(infra))
            {
                var query = new AberturaQuery(leitura);
                (await query.ListarProjetosEmRollbackAsync(c.Aplicacao.PublicId, Ct)).Should().BeEmpty();
                var aviso = (await query.ListarRollbacksNoArAsync(c.Aplicacao.PublicId, Ct)).Should().ContainSingle().Subject;
                (aviso.ProjetoId, aviso.PedidoPor, aviso.Motivo).Should().Be((c.Projetos[0].PublicId, "Beltrano", "o primeiro rollback"));
                aviso.Fatias.Should().Equal("B2");
            }

            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                await new RollbackRepositorio(ctx).AdicionarAsync(Pedir("o segundo rollback"), Ct);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var depois = ContextoDoCadastro.Novo(infra);
            var atual = await new RollbackRepositorio(depois).ObterAbertoDoProjetoAsync(projetoId, Ct);
            (atual!.Motivo, atual.Trava).Should().Be(("o segundo rollback", true));
        }
    }
}
