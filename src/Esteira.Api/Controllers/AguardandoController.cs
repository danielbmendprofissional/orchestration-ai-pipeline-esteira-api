using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Api.Paginacao;
using Esteira.Application.Aguardando;
using Esteira.Application.Common.Paginacao;
using Esteira.Domain.Common.Resultados;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E3b ("Aguardando você"): `Features:E3b` só vale com E3, E3c e P1; desligada qualquer uma, a rota não existe (404 sem corpo). Sessão por padrão.
    // A caixa é calculada na leitura, só das Aplicações em que a pessoa tem papel (MOR: todas). Paginada (ADR-0002); filtro `aplicacao`.
    [ApiController]
    [FeatureFlag("E3b", SemCorpo = true)]
    [FeatureFlag("E3", SemCorpo = true)]
    [FeatureFlag("E3c", SemCorpo = true)]
    [FeatureFlag("P1", SemCorpo = true)]
    [Route("api/v1/aguardando")]
    public class AguardandoController(IMediator mediator) : ControllerBase
    {
        [HttpGet]
        [ProducesResponseType<IReadOnlyList<ItemDaCaixaDto>>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        public async Task<Result<PaginaDto<ItemDaCaixaDto>>> Listar([FromQuery] Guid? aplicacao, CancellationToken cancellationToken)
        {
            var paginacao = Request.ObterPaginacao();
            if (!paginacao.IsSuccess)
                return Result<PaginaDto<ItemDaCaixaDto>>.Falha(paginacao.Errors.ToArray());

            return await mediator.Send(new ListarAguardandoQuery(paginacao.Value, aplicacao), cancellationToken);
        }

        // Só `{ total, decisoes }` para o contador do menu: sem paginar, a mesma caixa e a mesma flag.
        [HttpGet("contagem")]
        [ProducesResponseType<ContagemDaCaixaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        public async Task<Result<ContagemDaCaixaDto>> Contar(CancellationToken cancellationToken)
            => await mediator.Send(new ContarAguardandoQuery(), cancellationToken);
    }
}
