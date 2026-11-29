using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Esteira.Api.Entrada
{
    // A1b: limite de corpo reaproveitável das rotas de escrita do cadastro. Roda como filtro de recurso, antes do
    // model binding: recusa com 413 pelo Content-Length e limita o servidor (cobre chunked, que estoura na leitura).
    // Mesmo padrão do WebhookGitLabController; métodos sem corpo (GET/HEAD/OPTIONS) passam.
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    public sealed class LimiteDeCorpoAttribute : Attribute, IResourceFilter
    {
        public const int TamanhoMaximo = 64 * 1024;

        public void OnResourceExecuting(ResourceExecutingContext context)
        {
            var requisicao = context.HttpContext.Request;
            if (HttpMethods.IsGet(requisicao.Method) || HttpMethods.IsHead(requisicao.Method) || HttpMethods.IsOptions(requisicao.Method))
                return;

            var limite = context.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limite is { IsReadOnly: false })
                limite.MaxRequestBodySize = TamanhoMaximo;

            if (requisicao.ContentLength > TamanhoMaximo)
                context.Result = new StatusCodeResult(StatusCodes.Status413PayloadTooLarge);
        }

        public void OnResourceExecuted(ResourceExecutedContext context)
        {
        }
    }
}
