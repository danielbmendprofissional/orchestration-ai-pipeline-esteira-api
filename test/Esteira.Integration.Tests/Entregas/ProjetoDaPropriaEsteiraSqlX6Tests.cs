using AwesomeAssertions;
using Esteira.Domain.Aplicacoes;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // X6.4, critério 12: a regra "Projeto da própria Esteira" dá o mesmo resultado em memória e em SQL (PostgreSQL real).
    [Trait("Fatia", "X6")]
    public sealed class ProjetoDaPropriaEsteiraSqlX6Tests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static readonly (string Caminho, bool DaEsteira)[] Casos =
        [
            ("esteira-api", true),
            ("esteira-frontend", true),
            ("x6/esteira-api", true),
            ("x6/sub/esteira-frontend", true),
            ("\U0001F600/esteira-api", true),
            ("x6/\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600\U0001F600", false),
            ("x6/esteira-api\u00AD", false),
            ("x6/esteira-api\u200B", false),
            ("x6/\u00ADesteira-api", false),
            ("x6/esteira-frontend\u200B", false),
            ("x6/esteira\u00AD-frontend", false),
            ("x6/minha-esteira-api", false),
            ("x6/api", false),
            ("a", false)
        ];

        [Fact(DisplayName = "Critério 12: a expressão em SQL, o complemento e a propriedade em memória concordam, com caractere ignorável no caminho")]
        public async Task SqlEMemoriaConcordam()
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var aplicacao = AplicacaoEntity.Criar($"X6-Propria|{Guid.NewGuid():N}", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
            ctx.Add(aplicacao);
            await ctx.SaveChangesAsync(Ct);
            var projetos = Casos.Select(c => ProjetoEntity.Criar(aplicacao.Id, ContextoDoCadastro.IdUnico(), c.Caminho, "p", Stack.Dotnet)).ToList();
            ctx.AddRange(projetos);
            await ctx.SaveChangesAsync(Ct);

            var daAplicacao = ctx.Set<ProjetoEntity>().AsNoTracking().Where(p => p.AplicacaoId == aplicacao.Id);
            var dentro = await daAplicacao.Where(ProjetoEntity.EhDaPropriaEsteira).Select(p => p.Caminho).ToListAsync(Ct);
            var fora = await daAplicacao.Where(ProjetoEntity.ForaDaPropriaEsteira).Select(p => p.Caminho).ToListAsync(Ct);

            var esperadosDentro = Casos.Where(c => c.DaEsteira).Select(c => c.Caminho).ToList();
            var esperadosFora = Casos.Where(c => !c.DaEsteira).Select(c => c.Caminho).ToList();
            dentro.Should().BeEquivalentTo(esperadosDentro);
            fora.Should().BeEquivalentTo(esperadosFora);
            projetos.Where(p => p.DaPropriaEsteira).Select(p => p.Caminho).Should().BeEquivalentTo(esperadosDentro);
        }
    }
}
