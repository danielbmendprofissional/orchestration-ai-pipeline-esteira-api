using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Paginacao;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E1c.1: o número de consultas não cresce com o número de Entregas da página (PostgreSQL real).
    [Trait("Fatia", "E1c")]
    public sealed class ListaDeEntregasQueryE1cTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // Cada cenário é uma Aplicação com um Projeto e uma Entrega; o `sub` é membro das `quantas` primeiras.
        private async Task<int> ConsultasAsync(int quantas)
        {
            var sub = $"sub-e1c-{Guid.NewGuid():N}";
            for (var i = 0; i < quantas; i++)
            {
                var cenario = await CenarioDeEntrega.CriarAsync(infra);
                await using var ctx = ContextoDoCadastro.Novo(infra);
                ctx.Add(PapelAplicacaoEntity.Criar(cenario.Aplicacao.Id, sub, PapelAplicacao.Membro));
                await ctx.SaveChangesAsync(Ct);
            }

            var sql = new SqlCapturado();
            var opcoes = new DbContextOptionsBuilder<EsteiraReadContext>().UsarPostgres(infra.ConnectionString).AddInterceptors(sql).Options;
            await using var leitura = new EsteiraReadContext(opcoes);

            var pagina = await new ListaDeEntregasQuery(leitura).ListarAsync(new PaginacaoDto(), new FiltroDeEntregas("abertas", [], null), sub, false, Ct);

            pagina.Value.Itens.Should().HaveCount(quantas);
            return sql.Comandos.Count;
        }

        [Fact, DisplayName("A página é lida com o mesmo número de consultas, com uma ou com três Entregas")]
        public async Task ConsultasConstantes()
            => (await ConsultasAsync(3)).Should().Be(await ConsultasAsync(1));
    }
}
