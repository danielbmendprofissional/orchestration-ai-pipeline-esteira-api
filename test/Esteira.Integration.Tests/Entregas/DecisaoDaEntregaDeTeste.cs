using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // E7b: as Fatias aguardando nascem da decisão da Liberação da E7; o cenário marca a Entrega de origem como já decidida.
    internal static class DecisaoDaEntregaDeTeste
    {
        public static Task MarcarDecididaAsync(this DbContext ctx, long entregaId, CancellationToken ct)
            => ctx.Database.ExecuteSqlRawAsync(
                "UPDATE esteira.\"Entrega\" SET \"LiberacaoDecididaEm\" = now(), \"LiberacaoDecididaPorSub\" = 'sub-0' WHERE \"Id\" = {0}", [entregaId], ct);
    }
}
