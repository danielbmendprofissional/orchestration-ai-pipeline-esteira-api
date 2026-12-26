using System.Net;

namespace Esteira.Api.Seguranca
{
    // Marca o endpoint que só responde às redes configuradas em Seguranca:RedesPermitidas (X5).
    public sealed class SoRedesPermitidas;

    public static class RedesPermitidas
    {
        private static readonly string[] Padrao =
            ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];

        // O IP é o da conexão, já reescrito pelo UseForwardedHeaders: este middleware vem depois dele. Fora das redes a
        // resposta é 404, como se a rota não existisse. CIDR inválido derruba a partida.
        public static IApplicationBuilder UseRedesPermitidas(this IApplicationBuilder app)
        {
            var configuracao = app.ApplicationServices.GetRequiredService<IConfiguration>();
            var redes = (configuracao.GetSection("Seguranca:RedesPermitidas").Get<string[]>() ?? Padrao)
                .Select(IPNetwork.Parse)
                .ToArray();

            return app.Use((contexto, proximo) =>
            {
                if (contexto.GetEndpoint()?.Metadata.GetMetadata<SoRedesPermitidas>() is null || Permitido(redes, contexto.Connection.RemoteIpAddress))
                    return proximo(contexto);

                contexto.Response.StatusCode = StatusCodes.Status404NotFound;
                return Task.CompletedTask;
            });
        }

        // Sem IP remoto (servidor em memória) conta como local.
        private static bool Permitido(IPNetwork[] redes, IPAddress? ip)
        {
            if (ip is null)
                return true;

            var endereco = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
            return redes.Any(rede => rede.Contains(endereco));
        }
    }
}
