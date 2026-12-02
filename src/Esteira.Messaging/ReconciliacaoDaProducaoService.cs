using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Esteira.Messaging
{
    // E4: roda o ReconciliadorDaProducao a cada Orquestracao:IntervaloDaReconciliacaoSegundos (padrão 300). Um escopo por passada (o
    // reconciliador e o contexto são scoped) e uma passada que falha nunca derruba o host. Não usa Redis, então não há chave com prefixo.
    public sealed class ReconciliacaoDaProducaoService(IServiceScopeFactory escopos, ILogger<ReconciliacaoDaProducaoService> log)
        : BackgroundService
    {
        private const int IntervaloPadraoSegundos = 300;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var segundos = IntervaloPadraoSegundos;
                try
                {
                    using var escopo = escopos.CreateScope();
                    var opcoes = escopo.ServiceProvider.GetService<IOpcoesDaOrquestracao>();
                    if (opcoes is not null && opcoes.IntervaloDaReconciliacaoSegundos > 0)
                        segundos = opcoes.IntervaloDaReconciliacaoSegundos;

                    var liberadas = await escopo.ServiceProvider.GetRequiredService<ReconciliadorDaProducao>().ExecutarAsync(stoppingToken);
                    if (liberadas > 0)
                        log.LogInformation("Reconciliação da produção liberou {Total} ocupação(ões).", liberadas);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    log.LogWarning("Uma passada da reconciliação da produção falhou ({Tipo}); segue na próxima.", ex.GetType().Name);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(segundos), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
