using System.Globalization;
using System.Text.Json;
using System.Threading.RateLimiting;
using Esteira.Api.Erros;
using Esteira.Domain.Common.Resultados;
using Microsoft.AspNetCore.RateLimiting;

namespace Esteira.Api.Seguranca
{
    // Limite de requisições em /api/v1/auth/* (X5): janela fixa de 1 min por IP do cliente. O IP é o que o
    // UseForwardedHeaders deixou na conexão, por isso o UseRateLimiter vem depois dele. Sem IP (servidor em memória),
    // todos dividem a mesma partição. A contagem é por pod.
    public static class LimiteDeAuth
    {
        public const string Politica = "auth";

        public static IServiceCollection AddLimiteDeAuth(this IServiceCollection services, IConfiguration configuracao)
        {
            var porMinuto = configuracao.GetValue("Seguranca:LimiteDeAuthPorMinuto", 30);
            var janela = TimeSpan.FromMinutes(1);

            return services.AddRateLimiter(options =>
            {
                options.AddPolicy(Politica, contexto => RateLimitPartition.GetFixedWindowLimiter(
                    contexto.Connection.RemoteIpAddress?.ToString() ?? "sem-ip",
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = porMinuto, Window = janela, QueueLimit = 0 }));

                options.OnRejected = async (contexto, ct) =>
                {
                    var espera = contexto.Lease.TryGetMetadata(MetadataName.RetryAfter, out var informada) ? informada : janela;
                    var resposta = contexto.HttpContext.Response;
                    var erro = new Erro("auth.limite-excedido", "Muitas tentativas de acesso. Aguarde um minuto e tente de novo.", TipoErro.TooManyRequests);

                    resposta.StatusCode = MapaStatusErro.De(erro.Type);
                    resposta.Headers.RetryAfter = ((int)Math.Ceiling(espera.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                    await resposta.WriteAsJsonAsync(RespostaDeErro.De([erro]), new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
                };
            });
        }
    }
}
