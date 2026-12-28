namespace Esteira.Domain.Entregas
{
    // E4.4: escrita do Deploy por Destino (índice único EtapaFluxoId+Destino). O SaveChanges é do IUnitOfWork.
    public interface IDeployRepositorio
    {
        // O Deploy da Etapa naquele Destino (tracking); nulo se ainda não existe.
        Task<DeployEntity?> ObterAsync(long etapaFluxoId, string destino, CancellationToken cancellationToken = default);

        // Marca para gravar no SaveChanges do IUnitOfWork.
        Task<IReadOnlyList<DeployEntity>> ListarDaEtapaAsync(long etapaFluxoId, CancellationToken cancellationToken = default);

        Task AdicionarAsync(DeployEntity deploy, CancellationToken cancellationToken = default);
    }
}
