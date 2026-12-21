using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Liberacao;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E8.3 (Features:E4, E7, E7b e E8; desligada qualquer uma, a rota responde 404): reenvio do pedido da issue "Limpeza da Fatia <código>" de uma
    // Fatia excluída enquanto Pronta. Mesmo papel do Excluir (Aprovador de negócio ou MOR); inexistente e sem papel de leitura respondem o mesmo 404.
    [ApiController]
    [FeatureFlag("E4")]
    [FeatureFlag("E7")]
    [FeatureFlag("E7b")]
    [FeatureFlag("E8")]
    [Route("api/v1/aplicacoes/{aplicacaoId:guid}/fatias/{codigoFatia}")]
    public class LimpezaDaFatiaController(IMediator mediator) : ControllerBase
    {
        [HttpPost("limpeza")]
        [ProducesResponseType<FatiaExcluidaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Pedir(Guid aplicacaoId, string codigoFatia, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new PedirLimpezaCommand(aplicacaoId, codigoFatia), cancellationToken);
            return resultado.IsSuccess ? Ok(resultado.Value) : new ObjectResult(resultado);
        }
    }
}
