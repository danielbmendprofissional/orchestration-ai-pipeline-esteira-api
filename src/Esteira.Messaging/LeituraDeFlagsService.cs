using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Esteira.Messaging
{
    // E7.5: roda o LeitorDeDivergenciaDeFlag a cada Flags:IntervaloDeLeituraMinutos (padrão 15). Um escopo por passada (o leitor e o contexto são
    // scoped); com Features:E7 desligada a passada não faz nada, e uma passada que falha nunca derruba o host. Não usa Redis.
    public sealed class LeituraDeFlagsService(IServiceScopeFactory escopos, ILogger<LeituraDeFlagsService> log) : BackgroundService
    {
        private const int IntervaloPadraoMinutos = 15;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var minutos = IntervaloPadraoMinutos;
                try
                {
                    using var escopo = escopos.CreateScope();
                    var opcoes = escopo.ServiceProvider.GetService<IOpcoesDaOrquestracao>();
                    if (opcoes is not null && opcoes.IntervaloDeLeituraDeFlagsMinutos > 0)
                        minutos = opcoes.IntervaloDeLeituraDeFlagsMinutos;

                    if (opcoes?.E7Ligada == true)
                        await escopo.ServiceProvider.GetRequiredService<LeitorDeDivergenciaDeFlag>().ExecutarAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    log.LogWarning("Uma passada da leitura de flags falhou ({Tipo}); segue na próxima.", ex.GetType().Name);
                }

                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(minutos), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }
}
