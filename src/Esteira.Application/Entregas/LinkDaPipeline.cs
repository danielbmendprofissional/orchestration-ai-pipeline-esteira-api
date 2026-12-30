using System.Text;
using Esteira.Application.Entregas.Queries.Obter;

namespace Esteira.Application.Entregas
{
    // Só o servidor monta: GitLab:Url absoluta http(s) + caminho do Projeto (cada segmento escapado) + id numérico da pipeline.
    public static class LinkDaPipeline
    {
        public static string? Montar(IUrlDoGitLab gitlab, string? caminho, long? pipelineId)
        {
            if (pipelineId is null || string.IsNullOrWhiteSpace(caminho))
                return null;
            if (!Uri.TryCreate(gitlab.Base, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
                return null;

            var sb = new StringBuilder(baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
            foreach (var segmento in caminho.Split('/', StringSplitOptions.RemoveEmptyEntries))
                sb.Append('/').Append(Uri.EscapeDataString(segmento));
            return sb.Append("/-/pipelines/").Append(pipelineId.Value).ToString();
        }

        // Falha antes de a pipeline existir: o link leva à lista de pipelines do Projeto.
        public static string? Lista(IUrlDoGitLab gitlab, string? caminho)
            => Montar(gitlab, caminho, 0) is { } url ? url[..^2] : null;
    }
}
