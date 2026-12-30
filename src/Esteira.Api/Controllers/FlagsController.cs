using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Liberacao;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E7.4 (Features:E4 e Features:E7; desligada, as rotas respondem 404): Desligar e Reaplicar o flag de produção de uma Fatia. A autorização parte da Aplicação
    // da rota (Aprovador de negócio, Publicador ou MOR); inexistente e sem papel respondem o mesmo 404. Controller fino.
    [ApiController]
    [FeatureFlag("E4")]
    [FeatureFlag("E7")]
    [Route("api/v1/aplicacoes/{aplicacaoId:guid}/fatias/{codigoFatia}/flag")]
    public class FlagsController(IMediator mediator) : ControllerBase
    {
        // Campo anulável de propósito: a ausência cai em `flag.motivo-obrigatorio` (400), não em erro de binding.
        public sealed record DesligarRequest(string? Motivo, Guid? ProjetoId = null);

        [HttpGet]
        [ProducesResponseType<FlagsDaFatiaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> Obter(Guid aplicacaoId, string codigoFatia, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new FlagsDaFatiaQuery(aplicacaoId, codigoFatia), cancellationToken);
            return resultado.IsSuccess ? Ok(resultado.Value) : new ObjectResult(resultado);
        }

        [HttpPost("desligar")]
        [ProducesResponseType<FlagAlteradoDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Desligar(Guid aplicacaoId, string codigoFatia, [FromBody] DesligarRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new DesligarFlagCommand(aplicacaoId, codigoFatia, corpo?.Motivo, corpo?.ProjetoId), cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }

        [HttpPost("reaplicar")]
        [ProducesResponseType<FlagAlteradoDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Reaplicar(Guid aplicacaoId, string codigoFatia, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new ReaplicarFlagCommand(aplicacaoId, codigoFatia), cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }
    }
}
