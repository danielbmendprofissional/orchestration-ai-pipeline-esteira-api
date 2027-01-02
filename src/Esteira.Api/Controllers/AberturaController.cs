using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Commands.Abrir;
using Esteira.Application.Entregas.Queries.Abertura;
using Esteira.Domain.Common.Resultados;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E1a (Abertura por seleção). Desligada (`Features:E1a` ausente), a rota responde 404 sem corpo. Sem papel na Aplicação: 404, nunca 403.
    [ApiController]
    [FeatureFlag("E1a")]
    [Route("api/v1/aplicacoes/{id:guid}")]
    public class AberturaController(IMediator mediator) : ControllerBase
    {
        [HttpGet("abertura")]
        [ProducesResponseType<AberturaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<AberturaDto>> Obter(Guid id, CancellationToken cancellationToken)
            => await mediator.Send(new ObterAberturaQuery(id), cancellationToken);

        [HttpGet("main")]
        [ProducesResponseType<IReadOnlyList<MainDoProjetoDto>>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<IReadOnlyList<MainDoProjetoDto>>> ObterMain(Guid id, CancellationToken cancellationToken)
            => await mediator.Send(new ObterMainQuery(id), cancellationToken);

        // O cliente manda só códigos de Fatia; `ComFlag`, estado e Projetos tocados vêm do servidor.
        public sealed record FluxoDaAberturaRequest(Guid ProjetoId, string? TipoMudanca, List<string>? Fatias);

        public sealed record AbrirEntregaRequest(string? Nome, List<FluxoDaAberturaRequest>? Fluxos, bool RollbackConfirmado = false);

        [HttpPost("entregas")]
        [ProducesResponseType(StatusCodes.Status201Created)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Abrir(Guid id, [FromBody] AbrirEntregaRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(
                new AbrirEntregaPorSelecaoCommand(
                    id, corpo?.Nome,
                    corpo?.Fluxos?.Select(f => f is null ? null! : new FluxoDaSelecao(f.ProjetoId, f.TipoMudanca, f.Fatias)).ToList(),
                    corpo?.RollbackConfirmado ?? false),
                cancellationToken);

            return resultado.IsSuccess
                ? Created($"/api/v1/entregas/{resultado.Value}", null)
                : new ObjectResult(resultado);
        }
    }
}
