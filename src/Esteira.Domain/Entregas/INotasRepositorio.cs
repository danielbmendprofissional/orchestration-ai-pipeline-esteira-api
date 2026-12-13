namespace Esteira.Domain.Entregas
{
    // E5: escrita das Notas de entrega (EsteiraContext). A unicidade (FluxoId, CodigoFatia) é o índice único do banco.
    public interface INotasRepositorio
    {
        Task<IReadOnlyList<NotaDeEntregaEntity>> ListarDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default);

        // Com rastreio: o UPDATE leva a Versao lida como token de concorrência.
        Task<NotaDeEntregaEntity?> ObterPorCodigoAsync(long fluxoId, string codigoFatia, CancellationToken cancellationToken = default);

        Task AdicionarAsync(NotaDeEntregaEntity nota, CancellationToken cancellationToken = default);
    }
}
