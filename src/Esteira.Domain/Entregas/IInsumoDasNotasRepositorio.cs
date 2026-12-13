namespace Esteira.Domain.Entregas
{
    // E5.4: escrita do insumo das Notas (EsteiraContext). Um por Fluxo (índice único em FluxoId); quem grava é o IUnitOfWork.
    public interface IInsumoDasNotasRepositorio
    {
        // Com rastreio: a substituição vira UPDATE.
        Task<InsumoDasNotasEntity?> ObterAsync(long fluxoId, CancellationToken cancellationToken = default);

        Task AdicionarAsync(InsumoDasNotasEntity insumo, CancellationToken cancellationToken = default);

        // Depois de um conflito de gravação: solta o insumo pendente (Added -> fora, Modified -> relido) para refazer do zero.
        void DescartarPendentes();
    }
}
