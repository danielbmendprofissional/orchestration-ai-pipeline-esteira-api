using Esteira.Application.Aguardando;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Excecoes;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Aguardando
{
    // Decisão: Exceção pendente (AprovadorTecnico). Quem pediu não decide a própria Exceção, salvo o MOR (regra padrão).
    public sealed class FonteDeExcecaoPendente(EsteiraReadContext contexto) : IFonteDeItens
    {
        private const int MotivoMaximo = 300;

        public async Task<IReadOnlyList<CandidatoDeItem>> ListarAsync(ContextoDaCaixa caixa, CancellationToken cancellationToken = default)
        {
            var apps = await AplicacoesDaCaixa.IdsAsync(contexto, caixa, cancellationToken);
            if (apps.Count == 0)
                return [];

            var ids = apps.Keys.ToList();
            var pendentes = await contexto.Set<ExcecaoEntity>()
                .Where(e => ids.Contains(e.AplicacaoId) && e.Estado == EstadoExcecao.Pendente)
                .ToListAsync(cancellationToken);

            return [.. pendentes.Select(e => new CandidatoDeItem(
                SecaoDaCaixa.Decisoes, "aprovar-excecao", e.PublicId.ToString(), null, apps[e.AplicacaoId], "Aprovar Exceção",
                e.AchadoRegraId ?? e.AchadoFonte,
                $"{e.AchadoTitulo} · {EnumKebab.Texto(e.Tipo)} · válida até {e.ValidaAte:yyyy-MM-dd}",
                [$"Pedida por {e.PedidaPorNome}", $"Motivo: {(e.Motivo.Length > MotivoMaximo ? e.Motivo[..MotivoMaximo] : e.Motivo)}"],
                e.PedidaEm, PapelAplicacao.AprovadorTecnico, OperacaoAplicacao.DecidirExcecao, ["aprovar", "reprovar"], e.PedidaPorSub))];
        }
    }
}
