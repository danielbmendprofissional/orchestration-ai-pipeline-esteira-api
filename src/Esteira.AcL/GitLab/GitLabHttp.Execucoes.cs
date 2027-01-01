using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Common.Resultados;

namespace Esteira.AcL.GitLab
{
    // Jobs, linhas [ERRO] do log e retry. O log é texto da pipeline: só as linhas marcadas saem daqui, com teto.
    public sealed partial class GitLabHttp : IExecucoesDoGitLab
    {
        private const int NiveisDePipelineFilha = 3;
        private const int MaximoDeLinhasDeErro = 20;
        private const int TamanhoDaLinhaDeErro = 400;

        public async Task<Result<IReadOnlyList<JobGitLabDto>>> ListarJobsAsync(
            string grupoCaminho, long projetoId, long pipelineId, CancellationToken cancellationToken = default)
        {
            var jobs = new List<JobGitLabDto>();
            var falha = await JuntarJobsAsync(grupoCaminho, projetoId, pipelineId, NiveisDePipelineFilha, jobs, cancellationToken);
            return falha is null
                ? Result<IReadOnlyList<JobGitLabDto>>.Sucesso([.. jobs.OrderBy(j => j.Id)])
                : Result<IReadOnlyList<JobGitLabDto>>.Falha(falha);
        }

        private async Task<Erro?> JuntarJobsAsync(string grupo, long projetoId, long pipelineId, int niveis, List<JobGitLabDto> jobs, CancellationToken ct)
        {
            var doPipeline = await LerListaAsync(grupo, $"api/v4/projects/{projetoId}/pipelines/{pipelineId}/jobs?per_page={PorPagina}", ct);
            if (doPipeline.Erro is not null)
                return doPipeline.Erro;
            jobs.AddRange(doPipeline.Itens.Select(Job));

            var pontes = await LerListaAsync(grupo, $"api/v4/projects/{projetoId}/pipelines/{pipelineId}/bridges?per_page={PorPagina}", ct);
            if (pontes.Erro is not null)
                return pontes.Erro;

            foreach (var ponte in pontes.Itens)
            {
                var filha = ponte.TryGetProperty("downstream_pipeline", out var d) && d.ValueKind == JsonValueKind.Object ? d : (JsonElement?)null;
                if (filha is { } f && niveis > 1 && f.TryGetProperty("project_id", out var p) && p.GetInt64() == projetoId)
                {
                    var erro = await JuntarJobsAsync(grupo, projetoId, f.GetProperty("id").GetInt64(), niveis - 1, jobs, ct);
                    if (erro is not null)
                        return erro;
                }
                else if (filha is null && Job(ponte).Status == "failed")
                {
                    // A filha nem foi criada: a própria ponte é o passo que falhou.
                    jobs.Add(Job(ponte));
                }
            }

            return null;
        }

        private static JobGitLabDto Job(JsonElement j) => new(
            j.GetProperty("id").GetInt64(), j.GetProperty("name").GetString() ?? string.Empty, j.GetProperty("status").GetString() ?? string.Empty,
            j.TryGetProperty("allow_failure", out var a) && a.ValueKind == JsonValueKind.True);

        private async Task<(List<JsonElement> Itens, Erro? Erro)> LerListaAsync(string grupo, string url, CancellationToken ct)
        {
            var resposta = await ExecutarAsync(grupo, HttpMethod.Get, url, null, ct);
            if (resposta.Erro is not null)
                return ([], resposta.Erro);

            using var mensagem = resposta.Mensagem!;
            if (!mensagem.IsSuccessStatusCode)
                return ([], ErroDeEscritaDoProjeto(mensagem.StatusCode));

            using var documento = JsonDocument.Parse(await mensagem.Content.ReadAsStringAsync(ct));
            return ([.. documento.RootElement.EnumerateArray().Select(e => e.Clone())], null);
        }

        public async Task<Result<IReadOnlyList<string>>> ListarLinhasDeErroAsync(
            string grupoCaminho, long projetoId, long jobId, CancellationToken cancellationToken = default)
        {
            var resposta = await ExecutarAsync(grupoCaminho, HttpMethod.Get, $"api/v4/projects/{projetoId}/jobs/{jobId}/trace", null, cancellationToken);
            if (resposta.Erro is not null)
                return Result<IReadOnlyList<string>>.Falha(resposta.Erro);

            using var mensagem = resposta.Mensagem!;
            // O log pode estar no armazenamento de objetos: segue o endereço sem o token do bot.
            using var destino = mensagem.Headers.Location is { IsAbsoluteUri: true } endereco ? await http.GetAsync(endereco, cancellationToken) : null;
            var lida = destino ?? mensagem;
            if (!lida.IsSuccessStatusCode)
                return Result<IReadOnlyList<string>>.Falha(ErroDeEscritaDoProjeto(lida.StatusCode));

            return Result<IReadOnlyList<string>>.Sucesso(LinhasDeErro(await lida.Content.ReadAsStringAsync(cancellationToken)));
        }

        // O runner prefixa cada linha com data e fluxo, e o texto tem cores ANSI.
        public static IReadOnlyList<string> LinhasDeErro(string log)
        {
            var linhas = new List<string>();
            var dentro = false;
            foreach (var bruta in log.Split('\n'))
            {
                var linha = PrefixoDoRunner().Replace(CoresAnsi().Replace(bruta, string.Empty), string.Empty).TrimEnd();
                dentro = linha.StartsWith("[ERRO]", StringComparison.Ordinal) || (dentro && linha.StartsWith("  ", StringComparison.Ordinal));
                if (dentro)
                    linhas.Add(linha.Length > TamanhoDaLinhaDeErro ? linha[..TamanhoDaLinhaDeErro] : linha);
            }

            return linhas.TakeLast(MaximoDeLinhasDeErro).ToList();
        }

        [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
        private static partial Regex CoresAnsi();

        [GeneratedRegex(@"^\d{4}-\d\d-\d\dT[\d:.]+Z \d\d[OE][ +]?")]
        private static partial Regex PrefixoDoRunner();

        public async Task<Result> ReexecutarJobAsync(string grupoCaminho, long projetoId, long jobId, CancellationToken cancellationToken = default)
        {
            var resposta = await ExecutarAsync(grupoCaminho, HttpMethod.Post, $"api/v4/projects/{projetoId}/jobs/{jobId}/retry", null, cancellationToken);
            if (resposta.Erro is not null)
                return Result.Falha(resposta.Erro);

            using var mensagem = resposta.Mensagem!;
            return mensagem.IsSuccessStatusCode || mensagem.StatusCode == HttpStatusCode.Conflict
                ? Result.Sucesso()
                : Result.Falha(ErroDeEscritaDoProjeto(mensagem.StatusCode));
        }
    }
}
