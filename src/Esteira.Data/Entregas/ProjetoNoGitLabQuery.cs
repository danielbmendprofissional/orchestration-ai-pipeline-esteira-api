using Esteira.Application.Entregas.Execucoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    public sealed class ProjetoNoGitLabQuery(EsteiraReadContext contexto) : IProjetoNoGitLabQuery
    {
        public Task<ProjetoNoGitLab?> ObterAsync(Guid projetoPublicId, CancellationToken cancellationToken = default)
            => (from p in contexto.Set<ProjetoEntity>()
                join a in contexto.Set<AplicacaoEntity>() on p.AplicacaoId equals a.Id
                where p.PublicId == projetoPublicId
                select new ProjetoNoGitLab(a.GrupoGitLabCaminho, p.ProjetoGitLabId)).FirstOrDefaultAsync(cancellationToken);
    }
}
