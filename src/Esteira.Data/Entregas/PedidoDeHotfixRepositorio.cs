using Esteira.Data.Common.Persistence;
using Esteira.Domain.Entregas;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Entregas
{
    public sealed class PedidoDeHotfixRepositorio(EsteiraContext contexto) : IPedidoDeHotfixRepositorio
    {
        public async Task AdicionarAsync(PedidoDeHotfixEntity pedido, CancellationToken cancellationToken = default)
            => await contexto.Set<PedidoDeHotfixEntity>().AddAsync(pedido, cancellationToken);

        public Task<PedidoDeHotfixEntity?> ObterAsync(long aplicacaoId, long issueNumero, CancellationToken cancellationToken = default)
            => contexto.Set<PedidoDeHotfixEntity>()
                .FirstOrDefaultAsync(p => p.AplicacaoId == aplicacaoId && p.IssueNumero == issueNumero, cancellationToken);

        // Mesmo recorte do índice único filtrado (EntregaEntity.OcupaPedidoDeHotfix).
        public Task<Guid?> ObterEntregaDoPedidoAsync(long pedidoId, CancellationToken cancellationToken = default)
            => contexto.Set<EntregaEntity>().AsNoTracking()
                .Where(e => e.PedidoDeHotfixId == pedidoId && e.Situacao != SituacaoEntrega.Cancelada && e.SuperadaEm == null)
                .Select(e => (Guid?)e.PublicId)
                .FirstOrDefaultAsync(cancellationToken);

        public Task<bool> EntregaConcluidaDoPedidoAsync(long pedidoId, CancellationToken cancellationToken = default)
            => contexto.Set<EntregaEntity>().AsNoTracking()
                .AnyAsync(e => e.PedidoDeHotfixId == pedidoId && e.Situacao == SituacaoEntrega.Encerrada && e.SuperadaEm == null, cancellationToken);

        public Task<long?> ObterQuemPediuAsync(long pedidoId, CancellationToken cancellationToken = default)
            => contexto.Set<PedidoDeHotfixEntity>().AsNoTracking()
                .Where(p => p.Id == pedidoId)
                .Select(p => (long?)p.PedidoPorPessoaId)
                .FirstOrDefaultAsync(cancellationToken);
    }
}
