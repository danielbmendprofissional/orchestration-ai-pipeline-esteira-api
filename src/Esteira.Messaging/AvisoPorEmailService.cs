using Esteira.Application.Aguardando.Email;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Esteira.Messaging
{
    // E3b.4: roda o aviso por e-mail a cada Aviso:IntervaloMinutos (padrão 5). Um escopo por passada; com Features:E3b desligada a passada não faz
    // nada, e uma passada que falha nunca derruba o host (mesmo desenho do LembreteDeLimpezaService). Não usa Redis.
    public sealed class AvisoPorEmailService(IServiceScopeFactory escopos, ILogger<AvisoPorEmailService> log) : BackgroundService
    {
        private const int IntervaloPadraoMinutos = 5;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var minutos = IntervaloPadraoMinutos;
                try
                {
                    using var escopo = escopos.CreateScope();
                    var opcoes = escopo.ServiceProvider.GetService<IOpcoesDoAviso>();
                    if (opcoes is not null && opcoes.IntervaloMinutos > 0)
                        minutos = opcoes.IntervaloMinutos;

                    if (opcoes?.Ligada == true)
                        await escopo.ServiceProvider.GetRequiredService<EmissorDeAvisos>().ExecutarAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    log.LogWarning("Uma passada do aviso por e-mail falhou ({Tipo}); segue na próxima.", ex.GetType().Name);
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
