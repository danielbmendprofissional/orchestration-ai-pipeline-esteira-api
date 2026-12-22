using Esteira.Application.Aguardando.Email;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aguardando
{
    // Quem tem papel em alguma Aplicação, uma linha por `sub`, com o e-mail guardado no último login (PessoaEntity.Email). Sem Pessoa, e-mail nulo.
    // O MOR sem papel em Aplicação não entra: a role `mor` vem do IdP na sessão e não é guardada (limite conhecido, ver PENDENCIAS).
    public sealed class PessoasParaAvisoQuery(EsteiraReadContext contexto) : IPessoasParaAvisoQuery
    {
        public async Task<IReadOnlyList<PessoaParaAviso>> ListarAsync(CancellationToken cancellationToken = default)
        {
            var subs = await contexto.Set<PapelAplicacaoEntity>().AsNoTracking().Select(p => p.Usuario).Distinct().OrderBy(s => s).ToListAsync(cancellationToken);
            if (subs.Count == 0)
                return [];

            var emails = await contexto.Set<PessoaEntity>().AsNoTracking().Where(p => subs.Contains(p.Sub))
                .ToDictionaryAsync(p => p.Sub, p => p.Email, cancellationToken);
            return [.. subs.Select(s => new PessoaParaAviso(s, emails.GetValueOrDefault(s)))];
        }
    }
}
