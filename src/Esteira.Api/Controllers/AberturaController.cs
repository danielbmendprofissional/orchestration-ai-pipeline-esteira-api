using Esteira.Api.Erros;
using Esteira.Api.Features;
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
    }
}
