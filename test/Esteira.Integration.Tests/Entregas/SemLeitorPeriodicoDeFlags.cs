using Esteira.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.6: com Features:E7 ligada, cada API de teste sobe o leitor periódico de divergência, que na partida varre o banco inteiro e pede `ler-flags`
    // para Projetos de outros testes (mudando a tentativa que eles esperam). Os testes que só leem/escrevem pela borda HTTP o tiram do host.
    internal static class SemLeitorPeriodicoDeFlags
    {
        public static void Remover(IServiceCollection servicos)
        {
            foreach (var d in servicos.Where(x => x.ServiceType == typeof(IHostedService) && x.ImplementationType == typeof(LeituraDeFlagsService)).ToList())
                servicos.Remove(d);
        }
    }
}
