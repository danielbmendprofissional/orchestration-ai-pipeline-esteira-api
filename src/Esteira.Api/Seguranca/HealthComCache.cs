using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Esteira.Api.Seguranca
{
    // Cache do /health (X5): o resultado, saudável ou não, vale por `validade`, e com ele vencido só uma execução
    // consulta as dependências; quem chega junto espera a mesma. Por pod, em memória.
    public sealed class HealthComCache(HealthCheckService interno, TimeSpan validade, TimeProvider relogio) : HealthCheckService
    {
        private readonly object _trava = new();
        private Task<HealthReport>? _execucao;
        private long _concluidaEm;

        public override Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
        {
            // Um recorte das verificações não pode responder pelo conjunto, nem o contrário.
            if (predicate is not null)
                return interno.CheckHealthAsync(predicate, cancellationToken);

            Task<HealthReport> execucao;

            lock (_trava)
            {
                if (_execucao is null || Vencida(_execucao))
                    _execucao = Task.Run(ExecutarAsync, CancellationToken.None);

                execucao = _execucao;
            }

            // Quem desiste para de esperar; a execução, que é de todos, segue.
            return execucao.WaitAsync(cancellationToken);
        }

        // Em andamento não vence; a que estourou não é guardada.
        private bool Vencida(Task<HealthReport> execucao)
            => execucao.IsCompleted
               && (!execucao.IsCompletedSuccessfully || relogio.GetElapsedTime(Interlocked.Read(ref _concluidaEm)) >= validade);

        private async Task<HealthReport> ExecutarAsync()
        {
            var relatorio = await interno.CheckHealthAsync(null, CancellationToken.None);
            Interlocked.Exchange(ref _concluidaEm, relogio.GetTimestamp());
            return relatorio;
        }
    }

    public static class CacheDoHealth
    {
        // Envolve o HealthCheckService do ASP.NET (a implementação é interna). Chamar depois do AddHealthChecks.
        public static IServiceCollection AddCacheDoHealth(this IServiceCollection services, IConfiguration configuracao)
        {
            var validade = TimeSpan.FromSeconds(configuracao.GetValue("Seguranca:CacheDoHealthSegundos", 10));
            var original = services.Single(s => s.ServiceType == typeof(HealthCheckService));
            services.Remove(original);

            return services.AddSingleton<HealthCheckService>(sp => new HealthComCache(
                (HealthCheckService)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), validade, TimeProvider.System));
        }
    }
}
