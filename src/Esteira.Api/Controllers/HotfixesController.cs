using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Hotfixes;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Domain.Fatias;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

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

        public sealed record AprovarHotfixRequest(string? Motivo);

        public sealed record ReprovarHotfixRequest(string? Comentario);

        // E3c.4: decidem a MR `hotfix/*` do pedido (202; quem escreve no GitLab é o executor). Aprovador técnico ou MOR.
        // O motivo e o comentário são texto da pessoa: nunca vão para log. O corpo do aprovar é opcional.
        [HttpPost("{issue:long}/aprovar")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public Task<IActionResult> Aprovar(
            Guid aplicacaoId, long issue, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] AprovarHotfixRequest? corpo,
            CancellationToken cancellationToken)
            => Decidir(new DecidirHotfixCommand(aplicacaoId, issue, TipoAcaoBot.Aprovar, corpo?.Motivo), cancellationToken);

        [HttpPost("{issue:long}/reprovar")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public Task<IActionResult> Reprovar(Guid aplicacaoId, long issue, [FromBody] ReprovarHotfixRequest? corpo, CancellationToken cancellationToken)
            => Decidir(new DecidirHotfixCommand(aplicacaoId, issue, TipoAcaoBot.Reprovar, corpo?.Comentario), cancellationToken);

        [HttpPost("{issue:long}/reabrir")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public Task<IActionResult> Reabrir(Guid aplicacaoId, long issue, CancellationToken cancellationToken)
            => Decidir(new DecidirHotfixCommand(aplicacaoId, issue, TipoAcaoBot.Reabrir), cancellationToken);

        // E3c.5: abre a Entrega do pedido Pronto para Entrega (Membro ou MOR). 201 com o id e o Location da Entrega.
        [HttpPost("{issue:long}/entrega")]
        [ProducesResponseType<EntregaDeHotfixAbertaDto>(StatusCodes.Status201Created)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> AbrirEntrega(Guid aplicacaoId, long issue, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new AbrirEntregaDeHotfixCommand(aplicacaoId, issue), cancellationToken);
            return resultado.IsSuccess
                ? Created($"/api/v1/entregas/{resultado.Value}", new EntregaDeHotfixAbertaDto(resultado.Value))
                : new ObjectResult(resultado);
        }

        public sealed record EntregaDeHotfixAbertaDto(Guid Id);

        private async Task<IActionResult> Decidir(DecidirHotfixCommand comando, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(comando, cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }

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
