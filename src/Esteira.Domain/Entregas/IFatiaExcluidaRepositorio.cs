namespace Esteira.Domain.Entregas
{
    // E8: escrita da FatiaExcluida (EsteiraContext). A unicidade AplicacaoId+CodigoFatia é o índice único do banco; a violação sobe no
    // SaveChanges do UnitOfWork.
    public interface IFatiaExcluidaRepositorio
    {
        // Com rastreio. Código em qualquer caixa (normalizado para maiúsculas).
        Task<FatiaExcluidaEntity?> ObterAsync(long aplicacaoId, string codigoFatia, CancellationToken cancellationToken = default);

        // Com rastreio: as exclusões da Aplicação, por código.
        Task<IReadOnlyList<FatiaExcluidaEntity>> ListarDaAplicacaoAsync(long aplicacaoId, CancellationToken cancellationToken = default);

        Task AdicionarAsync(FatiaExcluidaEntity exclusao, CancellationToken cancellationToken = default);
    }
}
