using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Queries.Painel;
using Esteira.Domain.Common.Resultados;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // X2 (painel de indicadores da lista de Entregas). Só vale com a E1b e a E1c (a lista que ele complementa); flag desligada = a rota
    // nem casa (404 sem corpo). Sessão por padrão. Sem paginação.
    [ApiController]
    [FeatureFlag("E1b", SemCorpo = true)]
    [FeatureFlag("E1c", SemCorpo = true)]
    [FeatureFlag("X2", SemCorpo = true)]
    [Route("api/v1/entregas/painel")]
    public class PainelDeEntregasController(IMediator mediator) : ControllerBase
    {
        [HttpGet]
        [ProducesResponseType<PainelDeEntregasDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        public async Task<Result<PainelDeEntregasDto>> Obter([FromQuery] Guid[]? aplicacaoId, CancellationToken cancellationToken)
            => await mediator.Send(new PainelDeEntregasQuery(aplicacaoId), cancellationToken);
    }
}
