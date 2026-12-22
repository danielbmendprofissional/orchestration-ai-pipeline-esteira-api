using Esteira.Integration.Tests.Aplicacoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // X2: o banco é compartilhado pelo assembly. Ao fim de cada teste, as Entregas das Aplicações criadas pela classe (nome `<prefixo>|...`)
    // saem de aberta para cancelada, para não aparecerem na caixa "Aguardando você" (E3b) de outros testes (a do MOR vê todas as Aplicações).
    internal static class ResiduoX2
    {
        public static async Task EncerrarAsync(Esteira.Integration.Tests.Infraestrutura.InfraestruturaFixture infra, string prefixo)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            await ctx.Database.ExecuteSqlRawAsync(
                "UPDATE esteira.\"Entrega\" SET \"Situacao\" = 'cancelada' WHERE \"Situacao\" = 'aberta' AND \"AplicacaoId\" IN " +
                "(SELECT \"Id\" FROM esteira.\"Aplicacao\" WHERE \"Nome\" LIKE {0})",
                [prefixo + "|%"], CancellationToken.None);
        }
    }
}
