using Esteira.Application.Aguardando;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aguardando
{
    internal static class AplicacoesDaCaixa
    {
        // id interno -> PublicId das Aplicações do contexto (a única ponte do `long` interno para o que sai da API).
        public static async Task<Dictionary<long, Guid>> IdsAsync(EsteiraReadContext contexto, ContextoDaCaixa caixa, CancellationToken ct)
        {
            var publicas = caixa.Aplicacoes.Select(a => a.Id).ToList();
            if (publicas.Count == 0)
                return [];

            return await contexto.Set<AplicacaoEntity>().Where(a => publicas.Contains(a.PublicId))
                .Select(a => new { a.Id, a.PublicId }).ToDictionaryAsync(a => a.Id, a => a.PublicId, ct);
        }
    }
}
