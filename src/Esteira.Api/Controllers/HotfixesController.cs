using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Hotfixes;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E3c (ADR-0027): pedido de hotfix. `Features:E3c` só vale com P1, E1a, E1c e E3; desligada qualquer uma, a rota não existe (404 sem corpo).
    // Sem papel na Aplicação: 404; com papel sem ser Membro nem MOR: 403.
    [ApiController]
    [FeatureFlag("E3c", SemCorpo = true)]
    [FeatureFlag("P1", SemCorpo = true)]
    [FeatureFlag("E1a", SemCorpo = true)]
    [FeatureFlag("E1c", SemCorpo = true)]
    [FeatureFlag("E3", SemCorpo = true)]
    [Route("api/v1/aplicacoes/{aplicacaoId:guid}/hotfixes")]
    public class HotfixesController(IMediator mediator) : ControllerBase
    {
        public sealed record PedirHotfixRequest(Guid? ProjetoId, string? Motivo, string? Executor);

        // E3c.3: o bloco "Hotfixes pedidos". Só das Aplicações em que a pessoa tem papel (MOR: todas).
        [HttpGet("/api/v1/hotfixes")]
        [ProducesResponseType<ListaDeHotfixesDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> Listar([FromQuery] Guid? aplicacaoId, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new ListarHotfixesQuery(aplicacaoId), cancellationToken);
            return resultado.IsSuccess ? Ok(resultado.Value) : new ObjectResult(resultado);
        }

        // O motivo é texto da pessoa: nunca vai para log.
        [HttpPost]
        [ProducesResponseType<HotfixPedidoDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Pedir(Guid aplicacaoId, [FromBody] PedirHotfixRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(
                new PedirHotfixCommand(aplicacaoId, corpo?.ProjetoId, corpo?.Motivo, corpo?.Executor), cancellationToken);
            return resultado.IsSuccess ? Ok(resultado.Value) : new ObjectResult(resultado);
        }
    }
}
