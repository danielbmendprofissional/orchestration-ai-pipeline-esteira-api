namespace Esteira.Domain.Entregas
{
    public interface IBackupPrePublicacaoRepositorio
    {
        Task<BackupPrePublicacaoEntity?> ObterAsync(long fluxoId, CancellationToken cancellationToken = default);

        Task AdicionarAsync(BackupPrePublicacaoEntity backup, CancellationToken cancellationToken = default);

        // Depois de um conflito de gravação: solta o backup pendente para refazer do zero.
        void DescartarPendentes();
    }
}
