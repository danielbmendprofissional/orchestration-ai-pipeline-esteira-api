using Esteira.Application.Analises;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Excecoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Excecoes
{
    // E2b: ChaveDoTipo das Exceções vigentes da Aplicação no Ambiente: `ativa`, ValidaAte >= hoje (UTC, inclusive) e o Ambiente
    // entre os escolhidos. Vencida é derivada aqui, sem job. Sem flag: sem Exceção gravada o conjunto é vazio.
    public sealed class ExcecoesVigentesQuery(EsteiraReadContext contexto, TimeProvider relogio) : IExcecoesVigentesQuery
    {
        public async Task<IReadOnlySet<string>> ObterChavesCobertasAsync(long aplicacaoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
        {
            var hoje = DateOnly.FromDateTime(relogio.GetUtcNow().UtcDateTime);
            // Ambientes é texto em lista (campo privado): o filtro por Ambiente é na memória, sobre as poucas ativas vigentes da Aplicação.
            var vigentes = await contexto.Set<ExcecaoEntity>().AsNoTracking()
                .Where(e => e.AplicacaoId == aplicacaoId && e.Estado == EstadoExcecao.Ativa && e.ValidaAte >= hoje)
                .ToListAsync(cancellationToken);
            return vigentes.Where(e => e.Vigente(hoje, ambiente)).Select(e => e.ChaveDoTipo).ToHashSet();
        }
    }
}
