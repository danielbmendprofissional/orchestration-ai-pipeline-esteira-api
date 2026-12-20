using System.ComponentModel;
using System.Reflection;
using AwesomeAssertions;
using Esteira.Api.Controllers;
using Esteira.Api.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Features
{
    // E6.5, critério 19: as rotas de cancelar e rollback só existem com Features:E6 e Features:E4 ligadas; ausente = desligado = 404.
    [Trait("Fatia", "E6")]
    public class RotasDaE6ExigemE4E6Tests
    {
        public static TheoryData<MemberInfo> Rotas =>
        [
            typeof(EntregasController).GetMethod(nameof(EntregasController.CancelarFluxo))!,
            typeof(EntregasController).GetMethod(nameof(EntregasController.CancelarEntrega))!,
            typeof(EntregasController).GetMethod(nameof(EntregasController.PedirRollback))!,
            typeof(EntregasController).GetMethod(nameof(EntregasController.VoltarEntrega))!,
            typeof(EntregasController).GetMethod(nameof(EntregasController.ReexecutarRollback))!
        ];

        private static bool Responde404(MemberInfo rota, Dictionary<string, string?> config)
        {
            var atributos = rota.GetCustomAttributes<FeatureFlagAttribute>().ToList();
            if (rota is MethodInfo m)
                atributos.AddRange(m.DeclaringType!.GetCustomAttributes<FeatureFlagAttribute>());
            var configuracao = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
            var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(configuracao).BuildServiceProvider() };
            var contexto = new ResourceExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], []);
            foreach (var a in atributos)
            {
                a.OnResourceExecuting(contexto);
                if (contexto.Result is NotFoundResult)
                    break;
            }

            return contexto.Result is NotFoundResult;
        }

        [Theory, MemberData(nameof(Rotas)), DisplayName("E6: só com Features:E4 ligada (E6 ausente) a rota responde 404")]
        public void SemE6_404(MemberInfo rota)
            => Responde404(rota, new() { ["Features:E4"] = "true", ["Features:E1b"] = "true" }).Should().BeTrue();

        [Theory, MemberData(nameof(Rotas)), DisplayName("E6: com Features:E6 ligada e Features:E4 desligada a rota responde 404")]
        public void SemE4_404(MemberInfo rota)
            => Responde404(rota, new() { ["Features:E6"] = "true", ["Features:E1b"] = "true" }).Should().BeTrue();

        [Theory, MemberData(nameof(Rotas)), DisplayName("E6: com Features:E4 e Features:E6 ligadas a rota segue")]
        public void ComAmbas_Segue(MemberInfo rota)
            => Responde404(rota, new() { ["Features:E4"] = "true", ["Features:E6"] = "true", ["Features:E1b"] = "true" }).Should().BeFalse();
    }
}
