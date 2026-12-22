using Esteira.AcL.Email;
using Esteira.Application.Aguardando.Email;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.IoC
{
    public static class Email
    {
        // E3b: porta IEnviadorDeEmail com o adaptador SMTP. Sem Smtp:Host a API sobe normal e o envio é recusado.
        public static IServiceCollection AddEmail(this IServiceCollection services, IConfiguration configuration)
        {
            services.Configure<SmtpOptions>(configuration.GetSection(SmtpOptions.Secao));
            services.AddSingleton<IEnviadorDeEmail, EnviadorDeEmailSmtp>();
            return services;
        }
    }
}
