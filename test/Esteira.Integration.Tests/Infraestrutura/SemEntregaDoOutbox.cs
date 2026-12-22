using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Esteira.Integration.Tests.Infraestrutura
{
    internal static class SemEntregaDoOutboxExtensions
    {
        // Tira do host o delivery service do bus outbox: a linha publicada no commit fica na tabela. Só vale com BancoProprio (o delivery service
        // de qualquer outro host do mesmo banco a entregaria). Falha se não achar o serviço, para uma troca de versão do MassTransit não passar calada.
        public static void SemEntregaDoOutbox(this IServiceCollection services)
        {
            var entrega = services.Where(d => d.ServiceType == typeof(IHostedService)
                && d.ImplementationType?.Name.StartsWith("BusOutboxDeliveryService", StringComparison.Ordinal) == true).ToList();
            if (entrega.Count == 0)
                throw new InvalidOperationException("Delivery service do bus outbox não encontrado no host de teste.");
            foreach (var d in entrega)
                services.Remove(d);
        }
    }
}
