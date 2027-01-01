using Esteira.Domain.Common.Resultados;

namespace Esteira.Application.Interfaces.Integracoes
{
    // Um job de uma pipeline ou das filhas dela. Status é o do GitLab.
    public sealed record JobGitLabDto(long Id, string Nome, string Status, bool PermiteFalhar);

    // Porta do acompanhamento de uma execução: os jobs, as linhas que a pipeline marca com [ERRO] e o retry de um job.
    // O log inteiro não sai do adaptador.
    public interface IExecucoesDoGitLab
    {
        // Os jobs da pipeline e das pipelines filhas do mesmo Projeto, na ordem em que foram criados.
        Task<Result<IReadOnlyList<JobGitLabDto>>> ListarJobsAsync(string grupoCaminho, long projetoId, long pipelineId, CancellationToken cancellationToken = default);

        Task<Result<IReadOnlyList<string>>> ListarLinhasDeErroAsync(string grupoCaminho, long projetoId, long jobId, CancellationToken cancellationToken = default);

        Task<Result> ReexecutarJobAsync(string grupoCaminho, long projetoId, long jobId, CancellationToken cancellationToken = default);
    }
}
