using Esteira.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Infraestrutura
{
    internal static class SemReconciliacaoDeFundoExtensions
    {
        // A reconciliação da produção (E4) varre o banco inteiro, que os testes compartilham: a passada que cada host faz ao subir liberava as
        // ocupações semeadas por testes paralelos. Quem a testa chama o ReconciliadorDaProducao direto. AddHostedService registra o serviço como
        // IHostedService (implementação = o tipo), então RemoveAll<ReconciliacaoDaProducaoService> não acharia nada: remove pela implementação.
        public static IServiceCollection SemReconciliacaoDeFundo(this IServiceCollection services)
        {
            foreach (var d in services.Where(d => d.ImplementationType == typeof(ReconciliacaoDaProducaoService) || d.ImplementationType == typeof(LembreteDeLimpezaService) || d.ImplementationType == typeof(AvisoPorEmailService)).ToList())
                services.Remove(d);
            return services;
        }
    }
}
