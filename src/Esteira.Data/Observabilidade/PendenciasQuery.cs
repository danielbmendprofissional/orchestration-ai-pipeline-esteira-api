using Esteira.Application.Interfaces.Observabilidade;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Fatias;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Data.Observabilidade
{
    // Pelo EsteiraContext porque as tabelas do outbox só existem no modelo dele; só leitura.
    public sealed class PendenciasQuery(EsteiraContext contexto) : IPendenciasQuery
    {
        public async Task<Pendencias> ObterAsync(CancellationToken cancellationToken)
        {
            var acoes = contexto.Set<AcaoBotEntity>().AsNoTracking()
                .Where(a => a.Estado == EstadoAcaoBot.Pedida || a.Estado == EstadoAcaoBot.Executando);
            var outbox = contexto.Set<OutboxMessage>().AsNoTracking();

            return new Pendencias(
                await acoes.CountAsync(cancellationToken),
                await acoes.MinAsync(a => (DateTime?)a.PedidaEm, cancellationToken),
                await outbox.CountAsync(cancellationToken),
                await outbox.MinAsync(m => (DateTime?)m.SentTime, cancellationToken));
        }
    }
}
