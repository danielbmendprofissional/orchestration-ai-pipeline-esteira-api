using Esteira.Application.Aguardando;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aguardando
{
    // Para acompanhar (só lembrete, nunca bloqueia): Exceção ativa que a pessoa pediu e vence em até 7 dias (ou já venceu), pedido de Exceção
    // dela que espera o Aprovador técnico, e Fatia aguardando liberação além do prazo da Aplicação (para quem libera).
    public sealed class FonteParaAcompanhar(EsteiraReadContext contexto, TimeProvider relogio) : IFonteDeItens
    {
        public const int DiasDeAntecedencia = 7;

        public async Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa caixa, CancellationToken cancellationToken = default)
        {
            var apps = await AplicacoesDaCaixa.IdsAsync(contexto, caixa, cancellationToken);
            if (apps.Count == 0)
                return [];

            var agora = relogio.GetUtcNow().UtcDateTime;
            var candidatos = new List<CandidatoDeItem>();
            candidatos.AddRange(await ExcecoesAsync(caixa, apps, agora, cancellationToken));
            candidatos.AddRange(await LiberacoesAtrasadasAsync(caixa, apps, agora, cancellationToken));
            return candidatos;
        }

        private async Task<IEnumerable<CandidatoDeItem>> ExcecoesAsync(ContextoDaCaixa caixa, Dictionary<long, Guid> apps, DateTime agora, CancellationToken ct)
        {
            var ids = apps.Keys.ToList();
            var limite = DateOnly.FromDateTime(agora).AddDays(DiasDeAntecedencia);
            var minhas = await contexto.Set<ExcecaoEntity>()
                .Where(e => ids.Contains(e.AplicacaoId) && e.PedidaPorSub == caixa.Sub
                    && ((e.Estado == EstadoExcecao.Ativa && e.ValidaAte <= limite) || e.Estado == EstadoExcecao.Pendente))
                .ToListAsync(ct);

            return minhas.Select(e =>
            {
                var pendente = e.Estado == EstadoExcecao.Pendente;
                return new CandidatoDeItem(
                    SecaoDaCaixa.ParaAcompanhar, pendente ? "excecao-pendente" : "excecao-vencendo", e.PublicId.ToString(), null, apps[e.AplicacaoId],
                    pendente ? "Seu pedido de Exceção espera o Aprovador técnico" : e.ValidaAte < DateOnly.FromDateTime(agora) ? "Exceção vencida" : "Exceção perto de vencer",
                    e.AchadoRegraId ?? e.AchadoFonte, $"{e.AchadoTitulo} · {EnumKebab.Texto(e.Tipo)} · válida até {e.ValidaAte:yyyy-MM-dd}",
                    [], pendente ? e.PedidaEm : e.ValidaAte.AddDays(-DiasDeAntecedencia).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                    PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.Ver, [], e.PedidaPorSub,
                    (_, leitor) => new VereditoDoLeitor(leitor == e.PedidaPorSub, false));
            });
        }

        private async Task<IEnumerable<CandidatoDeItem>> LiberacoesAtrasadasAsync(ContextoDaCaixa caixa, Dictionary<long, Guid> apps, DateTime agora, CancellationToken ct)
        {
            var prazos = caixa.Aplicacoes.ToDictionary(a => a.Id, a => a.PrazoLimpezaDias);
            var ids = apps.Keys.ToList();
            var aguardando = await contexto.Set<LiberacaoDaFatiaEntity>()
                .Where(l => ids.Contains(l.AplicacaoId) && (l.Estado == EstadoLiberacao.Aguardando || l.Estado == EstadoLiberacao.LiberadaEmParte) && !l.SemFlag)
                .ToListAsync(ct);

            return aguardando
                .Where(l => l.CriadaEm < agora.AddDays(-prazos[apps[l.AplicacaoId]]))
                .Select(l => new CandidatoDeItem(
                    SecaoDaCaixa.ParaAcompanhar, "liberacao-atrasada", l.PublicId.ToString(), null, apps[l.AplicacaoId],
                    $"Fatia aguardando liberação há mais de {prazos[apps[l.AplicacaoId]]} dias", l.CodigoFatia, "Só lembrete: nada é bloqueado.",
                    [$"Publicada em {l.CriadaEm:yyyy-MM-dd}"], l.CriadaEm, PapelAplicacao.AprovadorNegocio, OperacaoAplicacao.LiberarFatia, [], null));
        }
    }
}
