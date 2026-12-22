using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Api.Paginacao;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Entregas.Queries.Listar;
using Esteira.Domain.Common.Resultados;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E1c (lista de Entregas). Controller próprio: o EntregasController é todo de Features:E1b. A lista só vale com a E1b (o destino de
    // cada linha). Flag desligada = a rota nem casa (404). Sessão por padrão.
    [ApiController]
    [FeatureFlag("E1b", SemCorpo = true)]
    [FeatureFlag("E1c", SemCorpo = true)]
    [Route("api/v1/entregas")]
    public class ListaDeEntregasController(IMediator mediator) : ControllerBase
    {
        [HttpGet]
        [ProducesResponseType<IReadOnlyList<EntregaNaListaDto>>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        public async Task<Result<PaginaDto<EntregaNaListaDto>>> Listar(
            [FromQuery] string? grupo, [FromQuery] Guid[]? aplicacaoId, [FromQuery] string? busca, CancellationToken cancellationToken)
        {
            var paginacao = Request.ObterPaginacao();
            if (!paginacao.IsSuccess)
                return Result<PaginaDto<EntregaNaListaDto>>.Falha(paginacao.Errors.ToArray());

            return await mediator.Send(new ListarEntregasQuery(paginacao.Value, grupo, aplicacaoId, busca), cancellationToken);
        }

        [HttpGet("contagens")]
        [ProducesResponseType<ContagensDeEntregaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        public async Task<Result<ContagensDeEntregaDto>> Contagens(
            [FromQuery] Guid[]? aplicacaoId, [FromQuery] string? busca, CancellationToken cancellationToken)
            => await mediator.Send(new ContarEntregasQuery(aplicacaoId, busca), cancellationToken);
    }
}
