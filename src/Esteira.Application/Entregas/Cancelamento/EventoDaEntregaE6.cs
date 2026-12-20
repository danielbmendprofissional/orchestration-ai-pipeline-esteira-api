using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Cancelamento
{
    // E6.5: o evento de tempo real (T1) depois do commit do cancelamento ou do pedido de rollback. A falha do tempo real nunca desfaz a decisão:
    // engole tudo, menos o cancelamento da chamada. `estado` em kebab-case (`cancelado`, `em-rollback`); a Etapa vai como `fluxo` (o Fluxo todo mudou).
    internal static class EventoDaEntregaE6
    {
        public static async Task PublicarAsync(
            IPublicadorDeEventos? eventos, IAcessoAplicacaoQuery? acesso, EntregaEntity entrega, FluxoEntity? fluxo, string estado, CancellationToken cancellationToken)
        {
            if (eventos is null || acesso is null)
                return;

            try
            {
                var aplicacao = await acesso.ObterPublicIdAsync(entrega.AplicacaoId, cancellationToken);
                var alvo = fluxo ?? entrega.Fluxos.FirstOrDefault();
                if (aplicacao is null || alvo is null)
                    return;
                await eventos.PublicarAsync(new EntregaAtualizada(aplicacao.Value, entrega.PublicId, alvo.PublicId, "fluxo", estado), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }
    }
}
