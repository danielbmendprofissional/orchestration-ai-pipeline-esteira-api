using Esteira.Domain.Common.Resultados;

namespace Esteira.Application.Interfaces.Integracoes
{
    // E3c.5: pergunta sobre o histórico de um repositório (porta separada da IGitLab).
    public interface IHistoricoDoGitLab
    {
        // true = o commit `shaDoCommit` é ancestral de `shaDeReferencia` (ou o próprio).
        Task<Result<bool>> ContemCommitAsync(
            string grupoCaminho, long projetoId, string shaDoCommit, string shaDeReferencia, CancellationToken cancellationToken = default);
    }
}
