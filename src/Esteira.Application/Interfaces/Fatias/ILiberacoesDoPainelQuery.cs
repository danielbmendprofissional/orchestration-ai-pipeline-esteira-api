using Esteira.Domain.Entregas;

namespace Esteira.Application.Interfaces.Fatias
{
    // E7b: a `LiberacaoDaFatia` como o Painel a lê. `EntregaId` é o PublicId da Entrega de origem (ADR-0014); o `long` interno não sai.
    public sealed record LiberacaoNoPainel(
        string CodigoFatia, EstadoLiberacao Estado, bool SemFlag, DateTime CriadaEm, bool LiberadaDepois,
        string? DecididaPorNome, string? ExcluidaPorNome, string? MotivoExclusao, Guid EntregaId, bool EntregaDecidida,
        DateTime? ExcluidaEm = null, long? IssueDeLimpezaNumero = null,
        // A pipeline da última liberação pedida (só em liberando ou falha-ao-liberar).
        string? ProjetoCaminho = null, long? PipelineId = null);

    // E8: a `FatiaExcluida` (Fatia excluída enquanto Pronta) como o Painel a lê.
    public sealed record ExclusaoNoPainel(
        string CodigoFatia, bool SemFlag, long? IssueDeLimpezaNumero, DateTime ExcluidaEm, string ExcluidaPorNome, string MotivoExclusao);

    // Leitura (EsteiraReadContext) de todas as Liberações das Aplicações pedidas, por PublicId da Aplicação: uma consulta, sem N+1.
    public interface ILiberacoesDoPainelQuery
    {
        Task<IReadOnlyDictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>> ListarAsync(IReadOnlyList<Guid> aplicacoes, CancellationToken cancellationToken = default);

        // E8: as `FatiaExcluida` das Aplicações pedidas (uma consulta, por PublicId da Aplicação).
        Task<IReadOnlyDictionary<Guid, IReadOnlyList<ExclusaoNoPainel>>> ListarExclusoesAsync(IReadOnlyList<Guid> aplicacoes, CancellationToken cancellationToken = default);
    }
}
