using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    public sealed class FilaAmbienteRepositorio(EsteiraContext contexto) : IFilaAmbienteRepositorio
    {
        public async Task<IReadOnlyList<FilaAmbienteEntity>> ListarAsync(long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
            => await contexto.Set<FilaAmbienteEntity>()
                .Where(f => f.ProjetoId == projetoId && f.Ambiente == ambiente)
                .OrderBy(f => f.EntrouEm).ThenBy(f => f.Id)
                .ToListAsync(cancellationToken);

        public async Task AdicionarAsync(FilaAmbienteEntity entrada, CancellationToken cancellationToken = default)
            => await contexto.Set<FilaAmbienteEntity>().AddAsync(entrada, cancellationToken);

        public void Remover(FilaAmbienteEntity entrada) => contexto.Set<FilaAmbienteEntity>().Remove(entrada);
    }
}
