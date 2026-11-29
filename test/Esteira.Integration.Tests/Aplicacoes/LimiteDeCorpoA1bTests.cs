using System.ComponentModel;
using System.Net;
using System.Reflection;
using System.Text;
using AwesomeAssertions;
using Esteira.Api.Controllers;
using Esteira.Api.Entrada;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Integration.Tests.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Esteira.Integration.Tests.Aplicacoes
{
    // A1b critério 6: corpo de rota de escrita do cadastro acima de 64 KB = 413 antes de processar.
    // O filtro e a cobertura por reflexão rodam sem Docker; o teste HTTP sobe a API (precisa dos containers).
    [Trait("Fatia", "A1b")]
    public class LimiteDeCorpoA1bTests
    {
        private const int Limite = 64 * 1024;

        private sealed class FeatureDeLimite : IHttpMaxRequestBodySizeFeature
        {
            public bool IsReadOnly => false;
            public long? MaxRequestBodySize { get; set; }
        }

        private static (ResourceExecutingContext Contexto, FeatureDeLimite Feature) Contexto(string metodo, long? tamanho)
        {
            var http = new DefaultHttpContext();
            http.Request.Method = metodo;
            http.Request.ContentLength = tamanho;
            var feature = new FeatureDeLimite();
            http.Features.Set<IHttpMaxRequestBodySizeFeature>(feature);
            return (new ResourceExecutingContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), [], []), feature);
        }

        [Fact, DisplayName("[A1b] Content-Length acima de 64 KB responde 413 sem seguir")]
        public void Acima_Responde413()
        {
            var (ctx, _) = Contexto("PUT", Limite + 1);

            new LimiteDeCorpoAttribute().OnResourceExecuting(ctx);

            ctx.Result.Should().BeOfType<StatusCodeResult>().Which.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        }

        [Theory, DisplayName("[A1b] Content-Length no limite ou ausente segue e limita o servidor a 64 KB")]
        [InlineData(Limite)]
        [InlineData(0)]
        [InlineData(null)]
        public void NoLimite_Segue(int? tamanho)
        {
            var (ctx, feature) = Contexto("POST", tamanho);

            new LimiteDeCorpoAttribute().OnResourceExecuting(ctx);

            ctx.Result.Should().BeNull();
            feature.MaxRequestBodySize.Should().Be(Limite);
        }

        [Fact, DisplayName("[A1b] Método sem corpo (GET) não é limitado")]
        public void Get_Segue()
        {
            var (ctx, _) = Contexto("GET", Limite * 10);

            new LimiteDeCorpoAttribute().OnResourceExecuting(ctx);

            ctx.Result.Should().BeNull();
        }

        private static readonly Type[] Controllers = [typeof(AplicacoesController), typeof(ProjetosController)];

        private static bool EhEscrita(MethodInfo m) => m.GetCustomAttributes<HttpMethodAttribute>()
            .Any(a => a.HttpMethods.Any(h => h is "POST" or "PUT" or "PATCH" or "DELETE"));

        [Fact, DisplayName("[A1b] Toda ação de escrita do cadastro leva o limite de corpo")]
        public void TodaEscritaTemLimite()
        {
            var semLimite = Controllers
                .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly), (c, m) => (c, m))
                .Where(x => EhEscrita(x.m))
                .Where(x => !x.m.IsDefined(typeof(LimiteDeCorpoAttribute), true) && !x.c.IsDefined(typeof(LimiteDeCorpoAttribute), true))
                .Select(x => $"{x.c.Name}.{x.m.Name}")
                .ToList();

            semLimite.Should().BeEmpty();
            Controllers.SelectMany(c => c.GetMethods()).Count(EhEscrita).Should().BeGreaterThanOrEqualTo(12);
        }
    }
}
