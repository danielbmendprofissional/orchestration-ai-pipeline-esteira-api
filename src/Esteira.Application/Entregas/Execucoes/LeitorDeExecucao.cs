using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Application.Entregas.Execucoes
{
    public sealed record ProjetoNoGitLab(string GrupoCaminho, long ProjetoGitLabId);

    // Porta de leitura: onde o Projeto mora no GitLab.
    public interface IProjetoNoGitLabQuery
    {
        Task<ProjetoNoGitLab?> ObterAsync(Guid projetoPublicId, CancellationToken cancellationToken = default);
    }

    // Estado: ok | rodando | falhou | aviso | espera.
    public sealed record PassoDaExecucaoDto(string Nome, string Estado, IReadOnlyList<string> Erros);

    public sealed record ExecucaoLida(IReadOnlyList<PassoDaExecucaoDto> Passos, IReadOnlyList<long> JobsSemRegistro)
    {
        public bool SoORegistroFalhou => JobsSemRegistro.Count > 0;
    }

    public interface ILeitorDeExecucao
    {
        Task<Result<ExecucaoLida>> LerAsync(ProjetoNoGitLab projeto, long pipelineId, CancellationToken cancellationToken = default);
    }

    public sealed class LeitorDeExecucao(IExecucoesDoGitLab gitlab) : ILeitorDeExecucao
    {
        // O que o template-ci escreve quando o envio do resultado à Esteira não é aceito (.esteira-lib).
        private const string FalhaDoRegistro = "[ERRO] A Esteira respondeu";

        public async Task<Result<ExecucaoLida>> LerAsync(ProjetoNoGitLab projeto, long pipelineId, CancellationToken cancellationToken = default)
        {
            var jobs = await gitlab.ListarJobsAsync(projeto.GrupoCaminho, projeto.ProjetoGitLabId, pipelineId, cancellationToken);
            if (!jobs.IsSuccess)
                return Result<ExecucaoLida>.Falha([.. jobs.Errors]);

            var passos = new List<PassoDaExecucaoDto>();
            var semRegistro = new List<long>();
            var outraFalha = false;
            foreach (var job in jobs.Value)
            {
                var estado = Estado(job);
                IReadOnlyList<string> erros = [];
                if (job.Status == "failed")
                {
                    var linhas = await gitlab.ListarLinhasDeErroAsync(projeto.GrupoCaminho, projeto.ProjetoGitLabId, job.Id, cancellationToken);
                    erros = linhas.IsSuccess ? linhas.Value : [];
                }

                if (estado == "falhou")
                {
                    if (SoDoRegistro(erros))
                    {
                        semRegistro.Add(job.Id);
                        estado = "aviso";
                    }
                    else
                    {
                        outraFalha = true;
                    }
                }

                passos.Add(new PassoDaExecucaoDto(Nome(job.Nome), estado, erros));
            }

            return Result<ExecucaoLida>.Sucesso(new ExecucaoLida(passos, outraFalha ? [] : semRegistro));
        }

        // As linhas recuadas são o detalhe (código: mensagem) da linha [ERRO] de cima.
        private static bool SoDoRegistro(IReadOnlyList<string> erros)
            => erros.Count > 0 && erros.All(l => l.StartsWith(FalhaDoRegistro, StringComparison.Ordinal) || l.StartsWith("  ", StringComparison.Ordinal));

        private static string Estado(JobGitLabDto job) => job.Status switch
        {
            "success" => "ok",
            "running" or "pending" => "rodando",
            "failed" => job.PermiteFalhar ? "aviso" : "falhou",
            "canceled" => "falhou",
            _ => "espera",
        };

        private static string Nome(string job) => job switch
        {
            "esteira-gate" => "Gate da política",
            "dast-zap" => "DAST",
            "dast-gate" => "Resultado do DAST",
            "esteira-resultado-dast" => "Registrar na Esteira",
            "rotulo-imagem" => "Rótulo da imagem",
            _ when job.StartsWith("deploy", StringComparison.Ordinal) => "Deploy " + job["deploy".Length..].TrimStart('-', ':'),
            _ when job.StartsWith("smoke", StringComparison.Ordinal) => "Smoke " + job["smoke".Length..].TrimStart('-', ':'),
            _ => job,
        };
    }
}
