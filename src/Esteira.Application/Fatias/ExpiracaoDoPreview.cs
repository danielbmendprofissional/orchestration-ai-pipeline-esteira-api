using System.Globalization;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas;
using Esteira.Application.Interfaces.Integracoes;

namespace Esteira.Application.Fatias
{
    // Quando o preview de uma Fatia será apagado: o `expira-em` (segundos desde 1970) que o template grava no repositório de deploy
    // (template-ci, deploy/preview.yml). Só leitura; sem o arquivo ou com o GitLab fora, a tela fica sem a data.
    public sealed class ExpiracaoDoPreview(IGitLab gitlab, IOpcoesDaOrquestracao opcoes)
    {
        public async Task<DateTimeOffset?> LerAsync(string grupo, string caminhoDoFront, string codigo, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(opcoes.RepositorioDeDeploy))
                return null;

            var (dominio, app) = NomeDaApp.De(caminhoDoFront);
            var arquivo = await gitlab.ObterArquivoDoRepositorioAsync(
                grupo, opcoes.RepositorioDeDeploy, $"previews/{dominio}/{app}/{codigo.ToLowerInvariant()}/expira-em", opcoes.BranchDeDeploy, ct);
            return arquivo.IsSuccess && long.TryParse(arquivo.Value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var segundos)
                && segundos < 253_402_300_800 // teto do DateTimeOffset
                    ? DateTimeOffset.FromUnixTimeSeconds(segundos)
                    : null;
        }
    }
}
