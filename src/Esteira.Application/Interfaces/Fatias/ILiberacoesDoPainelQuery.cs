using Esteira.Domain.Entregas;

namespace Esteira.Application.Interfaces.Fatias
{
    // E7b: a `LiberacaoDaFatia` como o Painel a lê. `EntregaId` é o PublicId da Entrega de origem (ADR-0014); o `long` interno não sai.
    public sealed record LiberacaoNoPainel(
        string CodigoFatia, EstadoLiberacao Estado, bool SemFlag, DateTime CriadaEm, bool LiberadaDepois,
        string? DecididaPorNome, string? ExcluidaPorNome, string? MotivoExclusao, Guid EntregaId, bool EntregaDecidida);

    // Leitura (EsteiraReadContext) de todas as Liberações das Aplicações pedidas, por PublicId da Aplicação: uma consulta, sem N+1.
    public interface ILiberacoesDoPainelQuery
    {
        Task<IReadOnlyDictionary<Guid, IReadOnlyList<LiberacaoNoPainel>>> ListarAsync(IReadOnlyList<Guid> aplicacoes, CancellationToken cancellationToken = default);
    }
}
