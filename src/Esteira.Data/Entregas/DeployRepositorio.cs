using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    public sealed class DeployRepositorio(EsteiraContext contexto) : IDeployRepositorio
    {
        public Task<DeployEntity?> ObterAsync(long etapaFluxoId, string destino, CancellationToken cancellationToken = default)
            => contexto.Set<DeployEntity>().FirstOrDefaultAsync(d => d.EtapaFluxoId == etapaFluxoId && d.Destino == destino, cancellationToken);

        public async Task<IReadOnlyList<DeployEntity>> ListarDaEtapaAsync(long etapaFluxoId, CancellationToken cancellationToken = default)
            => await contexto.Set<DeployEntity>().Where(d => d.EtapaFluxoId == etapaFluxoId).ToListAsync(cancellationToken);

        public async Task AdicionarAsync(DeployEntity deploy, CancellationToken cancellationToken = default)
            => await contexto.Set<DeployEntity>().AddAsync(deploy, cancellationToken);
    }
}
