using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Domain.Aplicacoes;

namespace Esteira.Application.Aguardando
{
    // Decisão: MR de Fatia em revisão (AprovadorTecnico, DecidirFatia). Lê o mesmo instantâneo do Painel (P1); Aplicação com falha ou sem
    // workspace fica de fora, sem erro. O instantâneo não guarda a data da MR: `Desde` é a leitura do instantâneo.
    public sealed class FonteDeFatiaEmRevisao(IPainelDeFatias painel) : IFonteDeItens
    {
        public async Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa contexto, CancellationToken cancellationToken = default)
        {
            var comWorkspace = contexto.Aplicacoes.Where(a => a.WorkspaceId is not null).ToList();
            if (comWorkspace.Count == 0)
                return [];

            var resultados = await painel.ObterAsync([.. comWorkspace.Select(a => a.Entrada)], cancellationToken);
            var porChave = resultados.ToDictionary(r => r.Chave);
            var candidatos = new List<CandidatoDeItem>();

            foreach (var app in comWorkspace)
            {
                if (!porChave.TryGetValue(app.Id.ToString(), out var resultado) || resultado.Situacao != SituacaoDoPainel.Ok)
                    continue;

                var desde = resultado.GeradoEm?.UtcDateTime ?? DateTime.UtcNow;
                foreach (var fatia in resultado.Fatias.Where(f => f.Estado.Estado == EstadoDaFatia.EmRevisao))
                {
                    candidatos.Add(new CandidatoDeItem(
                        SecaoDaCaixa.Decisoes, "aprovar-fatia", $"{app.Id}:{fatia.Codigo}", null, app.Id,
                        $"Aprovar a Fatia {fatia.Codigo}", fatia.Codigo, fatia.Titulo,
                        fatia.Estado.Progresso is { } progresso ? [progresso] : [],
                        desde, PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.DecidirFatia, ["aprovar", "reprovar"], null));
                }
            }

            return candidatos;
        }
    }
}
