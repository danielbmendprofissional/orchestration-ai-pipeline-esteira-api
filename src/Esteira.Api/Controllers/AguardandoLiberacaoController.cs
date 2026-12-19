using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Liberacao;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E7b.2 (Features:E4, Features:E7 e Features:E7b; desligada qualquer uma, as rotas respondem 404): Liberar depois uma Fatia aguardando liberação
    // (sem smoke nem ZAP). A autorização parte da Aplicação da rota (Aprovador de negócio ou MOR); inexistente e sem papel respondem o mesmo 404.
    [ApiController]
    [FeatureFlag("E4")]
    [FeatureFlag("E7")]
    [FeatureFlag("E7b")]
    [Route("api/v1/aplicacoes/{aplicacaoId:guid}/fatias/{codigoFatia}")]
    public class AguardandoLiberacaoController(IMediator mediator) : ControllerBase
    {
        // Campo anulável de propósito: corpo ausente é válido (só o MOR autoaprovando precisa do motivo).
        public sealed record LiberarDepoisRequest(string? MotivoAutoaprovacao);

        [HttpPost("liberar")]
        [ProducesResponseType<FatiaLiberadaDepoisDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Liberar(Guid aplicacaoId, string codigoFatia, [FromBody] LiberarDepoisRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new LiberarDepoisCommand(aplicacaoId, codigoFatia, corpo?.MotivoAutoaprovacao), cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }

        // `motivo` anulável de propósito: ausente vira 400 exclusao.motivo-invalido do domínio (10 a 2000 caracteres).
        public sealed record ExcluirFatiaRequest(string? Motivo);

        // E7b.4: Excluir a Fatia aguardando liberação (a limpeza é da E8b). Aprovador de negócio ou MOR.
        [HttpPost("excluir")]
        [ProducesResponseType<FatiaExcluidaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Excluir(Guid aplicacaoId, string codigoFatia, [FromBody] ExcluirFatiaRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new ExcluirFatiaCommand(aplicacaoId, codigoFatia, corpo?.Motivo), cancellationToken);
            return resultado.IsSuccess ? Ok(resultado.Value) : new ObjectResult(resultado);
        }
    }
}
