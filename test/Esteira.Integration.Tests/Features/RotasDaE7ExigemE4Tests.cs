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
    // E7 (nit da review): as rotas da E7 seguem a mesma regra de `E7Ligada` (Features:E7 e também Features:E4); desligado = 404.
    [Trait("Fatia", "E7")]
    public class RotasDaE7ExigemE4Tests
    {
        public static TheoryData<MemberInfo> Rotas =>
        [
            typeof(FlagsController),
            typeof(EntregasController).GetMethod(nameof(EntregasController.Liberar))!,
            typeof(EntregasController).GetMethod(nameof(EntregasController.ReexecutarLiberacao))!
        ];

        private static bool Responde404(MemberInfo rota, Dictionary<string, string?> config)
        {
            var atributos = rota.GetCustomAttributes<FeatureFlagAttribute>().ToList();
            if (rota is MethodInfo m)
                atributos.AddRange(m.DeclaringType!.GetCustomAttributes<FeatureFlagAttribute>());
            var configuracao = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
            var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(configuracao).BuildServiceProvider() };
            var contexto = new ResourceExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], []);
            foreach (var a in atributos.Where(a => a.Fatia is "E4" or "E7"))
                a.OnResourceExecuting(contexto);
            return contexto.Result is NotFoundResult;
        }

        [Theory, MemberData(nameof(Rotas)), DisplayName("E7: com Features:E7 ligada e Features:E4 desligada a rota responde 404")]
        public void SemE4_404(MemberInfo rota)
            => Responde404(rota, new() { ["Features:E7"] = "true" }).Should().BeTrue();

        [Theory, MemberData(nameof(Rotas)), DisplayName("E7: com Features:E4 e Features:E7 ligadas a rota segue")]
        public void ComAmbas_Segue(MemberInfo rota)
            => Responde404(rota, new() { ["Features:E4"] = "true", ["Features:E7"] = "true" }).Should().BeFalse();
    }
}
