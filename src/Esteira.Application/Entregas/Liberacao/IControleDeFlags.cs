using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Liberacao
{
    // E7 (spec 09-liberacao-e-flags.md, "Backend"): controle do flag de produção. Chamado dentro da transação de quem decide, nunca do
    // controller. Nesta ticket (E7.1) só a criação da Liberação da Fatia; decidir, desligar, reaplicar e o fim da pipeline entram nas
    // tickets seguintes.
    public interface IControleDeFlags
    {
        // Chamado por AoConcluirProducaoAsync: cria a Liberação da Fatia (`aguardando` ou, sem flag, `liberada`) quando todos os Fluxos
        // vivos da Fatia na Entrega têm a prd concluida. Idempotente. Não grava (quem chama confirma a transação).
        Task<Result> AoPublicarFatiaAsync(FluxoEntity fluxo, CancellationToken cancellationToken = default);
    }
}
