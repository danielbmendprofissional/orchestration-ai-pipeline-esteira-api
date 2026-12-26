using Microsoft.AspNetCore.Hosting;

namespace Esteira.Integration.Tests.Infraestrutura
{
    // ADR-0026: o appsettings.json nasce com todos os flags ligados. O host de teste parte de desligado (fora A1 e A1b) e cada teste
    // liga o que precisa: assim "flag desligada" continua testável. P1 vem ligado pelo appsettings.Development.json.
    public static class FlagsNeutras
    {
        public static void DesligarFlags(this IWebHostBuilder builder)
        {
            foreach (var flag in new[] { "E1a", "E1b", "E1c", "E2", "E2b", "E3", "E3b", "E3c", "E4", "E4b", "E4c", "E5", "E6", "E7", "E7b", "E7c",
                "E8", "E8b", "P2", "T1", "X1", "X2", "X3", "X4" })
                builder.UseSetting($"Features:{flag}", "false");
        }
    }
}
