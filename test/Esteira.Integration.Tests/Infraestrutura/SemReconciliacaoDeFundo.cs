using Esteira.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Infraestrutura
{
    internal static class SemReconciliacaoDeFundoExtensions
    {
        // Os varredores de fundo (reconciliação da produção, lembrete, aviso, leitor de flags, consulta de pipelines) agem sobre o banco inteiro, que
        // os testes compartilham: a passada que cada host faz ao subir liberava ocupações, pedia leituras e concluía Ações de testes paralelos. Quem
        // testa um deles chama o serviço da Application direto. AddHostedService registra o serviço como IHostedService (implementação = o tipo),
        // então RemoveAll<ReconciliacaoDaProducaoService> não acharia nada: remove pela implementação.
        public static IServiceCollection SemReconciliacaoDeFundo(this IServiceCollection services)
        {
            Type[] varredores =
            [
                typeof(ReconciliacaoDaProducaoService), typeof(LembreteDeLimpezaService), typeof(AvisoPorEmailService),
                typeof(LeituraDeFlagsService), typeof(ConsultaDePipelinesService)
            ];
            foreach (var d in services.Where(d => varredores.Contains(d.ImplementationType)).ToList())
                services.Remove(d);
            return services;
        }
    }
}
