using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Esteira.Messaging
{
    // E8b.4: roda o LembreteDeLimpeza a cada Limpeza:IntervaloDoLembreteMinutos (padrão 360). Um escopo por passada (o lembrete e o contexto são
    // scoped); com Features:E8b desligada a passada não faz nada, e uma passada que falha nunca derruba o host. Não usa Redis.
    public sealed class LembreteDeLimpezaService(IServiceScopeFactory escopos, ILogger<LembreteDeLimpezaService> log) : BackgroundService
    {
        private const int IntervaloPadraoMinutos = 360;

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var minutos = IntervaloPadraoMinutos;
                try
                {
                    using var escopo = escopos.CreateScope();
                    var opcoes = escopo.ServiceProvider.GetService<IOpcoesDaEntrega>();
                    if (opcoes is not null && opcoes.IntervaloDoLembreteDeLimpezaMinutos > 0)
                        minutos = opcoes.IntervaloDoLembreteDeLimpezaMinutos;

                    if (opcoes?.E8bLigada == true)
                    {
                        var comentarios = await escopo.ServiceProvider.GetRequiredService<LembreteDeLimpeza>().ExecutarAsync(stoppingToken);
                        if (comentarios > 0)
                            log.LogInformation("Lembrete de limpeza comentou em {Total} issue(s).", comentarios);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    log.LogWarning("Uma passada do lembrete de limpeza falhou ({Tipo}); segue na próxima.", ex.GetType().Name);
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
