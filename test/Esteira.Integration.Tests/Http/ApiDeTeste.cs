using Esteira.Api.Autenticacao;
using Esteira.Integration.Tests.Infraestrutura;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;

namespace Esteira.Integration.Tests.Http
{
    // WebApplicationFactory sobre a API de verdade (Program) apontando pros containers da fixture.
    // Nenhuma rota de teste exige sessão, então o Keycloak fica com authority fake — nenhum token é validado.
    public sealed class ApiDeTeste(InfraestruturaFixture infra) : WebApplicationFactory<Program>
    {
        // Sufixo por instância (uma por classe de teste): filas e exchanges do MassTransit não se misturam entre classes em paralelo. Estático, a fila
        // de Ações era dividida entre todas, e o GitLab falso (ou o host já descartado) de outra classe consumia a Ação deste teste.
        public string AmbienteMensageria { get; } = $"t{Guid.NewGuid():N}"[..12];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.DesligarFlags();
            builder.UseEnvironment("Development");

            // Chaves do contrato da infra (docs/agents/infra-local.md), com Keycloak fake.
            builder.UseSetting("Keycloak:Authority", "https://keycloak.fake/realms/esteira");
            builder.UseSetting("Keycloak:ClientId", "esteira-api");
            builder.UseSetting("Keycloak:ClientSecret", "segredo-de-teste");
            builder.UseSetting("Autenticacao:RequerHttps", "false");
            // O TestServer não tem IP remoto: a classe inteira cai na mesma partição do limite de /auth (X5).
            builder.UseSetting("Seguranca:LimiteDeAuthPorMinuto", "100000");

            foreach (var (chave, valor) in infra.Configuracao(AmbienteMensageria))
                builder.UseSetting(chave, valor);

            builder.ConfigureTestServices(services =>
            {
                // Keycloak falso: o teste programa a troca de code (ProvedorOidcFalso).
                services.SemReconciliacaoDeFundo();
                // GitLab falso padrão: o consumer das Ações do bot roda em todo host e a fila é dividida; o GitLab real (sem token) falharia a Ação de outro teste.
                services.RemoveAll<Esteira.Application.Interfaces.Integracoes.IGitLab>();
                services.AddSingleton(Entregas.GitLabDaLiberacaoFalso.Novo());
                services.RemoveAll<IProvedorOidc>();
                services.AddSingleton<ProvedorOidcFalso>();
                services.AddSingleton<IProvedorOidc>(sp => sp.GetRequiredService<ProvedorOidcFalso>());

                // O controller e os requests de teste moram neste assembly, não no da Api.
                services.AddControllers()
                    .AddApplicationPart(typeof(ResultadoDeTesteController).Assembly)
                    .AddNewtonsoftJson();

                services.AddDbContext<Paginacao.ContextoDePaginacao>(o => o.UseNpgsql(infra.ConnectionString));

                services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(PedidoComValor).Assembly));

                // Validators de teste moram neste assembly; sem isso o pipeline de validação não os enxerga.
                services.AddValidatorsFromAssembly(typeof(PedidoValidado).Assembly);

                // O Serilog da API lê sinks do container (ReadFrom.Services): o teste enxerga o log emitido.
                services.AddSingleton<LogDeTeste>();
                services.AddSingleton<ILogEventSink>(sp => sp.GetRequiredService<LogDeTeste>());
            });
        }
    }
}
