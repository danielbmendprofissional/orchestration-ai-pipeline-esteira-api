using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Api.Paginacao;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Consultas;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Domain.Common.Resultados;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // P1 (Painel de Fatias). Só leitura: nenhuma rota escreve no GitLab. Flag `Features:P1`; ausente = 404.
    // Sem papel na Aplicação (e sem MOR) a Aplicação não existe para a pessoa: 404, nunca 403.
    [ApiController]
    [FeatureFlag("P1")]
    [Route("api/v1")]
    public class FatiasController(IMediator mediator) : ControllerBase
    {
        public sealed record ReprovarFatiaRequest(string? Comentario);

        // Lista paginada em memória sobre o instantâneo (ADR-0002). Diferente das outras listas, o body é um envelope
        // (`itens`, `avisos`, `aplicacoes`, `geradoEm`, `desatualizado`) porque o front precisa dos avisos por Aplicação,
        // inclusive das que não têm nenhuma Fatia; a página continua nos headers X-*.
        [HttpGet("fatias")]
        [ProducesResponseType<PainelListaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> Listar(
            [FromQuery] string? aba, [FromQuery] string? fatia, [FromQuery] string? projeto, [FromQuery] string? aplicacoes,
            CancellationToken cancellationToken)
        {
            var paginacao = Request.ObterPaginacao();
            if (!paginacao.IsSuccess)
                return new ObjectResult(Result<PainelListaDto>.Falha(paginacao.Errors.ToArray()));

            var resultado = await mediator.Send(new ListarFatiasQuery(paginacao.Value, aba, fatia, projeto, aplicacoes), cancellationToken);
            if (!resultado.IsSuccess)
                return new ObjectResult(resultado);

            var lista = resultado.Value;
            Response.Headers[HeadersPaginacao.Total] = lista.Total.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Response.Headers[HeadersPaginacao.TotalPaginas] = lista.TotalPaginas.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Response.Headers[HeadersPaginacao.Pagina] = lista.Pagina.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Response.Headers[HeadersPaginacao.TamanhoPagina] = lista.TamanhoPagina.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Ok(lista);
        }

        [HttpPost("aplicacoes/{id:guid}/fatias/atualizar")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status429TooManyRequests)]
        public async Task<Result> Atualizar(Guid id, CancellationToken cancellationToken)
            => await mediator.Send(new AtualizarFatiasCommand(id), cancellationToken);

        // Pedidos de hotfix (ADR-0027) da Aplicação, lidos do workspace. Consumido pela E3c.
        [HttpGet("aplicacoes/{id:guid}/hotfixes")]
        [ProducesResponseType<HotfixesDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<HotfixesDto>> Hotfixes(Guid id, CancellationToken cancellationToken)
            => await mediator.Send(new ObterHotfixesQuery(id), cancellationToken);

        [HttpGet("aplicacoes/{id:guid}/fatias/{codigo}")]
        [ProducesResponseType<GavetaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<GavetaDto>> Gaveta(Guid id, string codigo, CancellationToken cancellationToken)
            => await mediator.Send(new ObterGavetaQuery(id, codigo), cancellationToken);

        // P2: registram a decisão e pedem a Ação do bot (202); nada escreve no GitLab aqui (a execução é da P2b).
        // Flag `Features:P2` (ausente = 404, mesmo para MOR). Sem papel na Aplicação: 404; com papel sem a operação: 403.
        [HttpPost("aplicacoes/{id:guid}/fatias/{codigo}/review")]
        [FeatureFlag("P2")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> AbrirReview(Guid id, string codigo, CancellationToken cancellationToken)
            => Aceito(await mediator.Send(new AbrirReviewCommand(id, codigo), cancellationToken));

        // Flag `Features:P2`: prorroga o preview (roda de novo o pipeline de preview com a validade pedida, 1 a 365 dias).
        [HttpPost("aplicacoes/{id:guid}/fatias/{codigo}/preview/prorrogar")]
        [FeatureFlag("P2")]
        [ProducesResponseType<PreviewProrrogadoDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> ProrrogarPreview(Guid id, string codigo, [FromBody] ProrrogarPreviewRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new ProrrogarPreviewCommand(id, codigo, corpo?.Dias ?? 0), cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }

        public sealed record ProrrogarPreviewRequest(int Dias);

        // Flag `Features:P2`: apaga o preview agora (pipeline `preview-destroy`); a merge request continua aberta.
        [HttpPost("aplicacoes/{id:guid}/fatias/{codigo}/preview/apagar")]
        [FeatureFlag("P2")]
        [ProducesResponseType<PreviewApagadoDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> ApagarPreview(Guid id, string codigo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new ApagarPreviewCommand(id, codigo), cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }

        [HttpPost("aplicacoes/{id:guid}/fatias/{codigo}/aprovar")]
        [FeatureFlag("P2")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Aprovar(Guid id, string codigo, CancellationToken cancellationToken)
            => Aceito(await mediator.Send(new AprovarFatiaCommand(id, codigo), cancellationToken));

        // O comentário é texto do humano: nunca vai para log, e a validação (1 a 2000) é do comando.
        [HttpPost("aplicacoes/{id:guid}/fatias/{codigo}/reprovar")]
        [FeatureFlag("P2")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Reprovar(Guid id, string codigo, [FromBody] ReprovarFatiaRequest? corpo, CancellationToken cancellationToken)
            => Aceito(await mediator.Send(new ReprovarFatiaCommand(id, codigo, corpo?.Comentario ?? string.Empty), cancellationToken));

        // P2c: reabre a MR fechada pela reprovação (Fatia em correção). Sem corpo: o comentário na MR é fixo, do executor.
        [HttpPost("aplicacoes/{id:guid}/fatias/{codigo}/reabrir")]
        [FeatureFlag("P2")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Reabrir(Guid id, string codigo, CancellationToken cancellationToken)
            => Aceito(await mediator.Send(new ReabrirFatiaCommand(id, codigo), cancellationToken));

        // P2b: repete uma Ação do bot que falhou (cria a seguinte da mesma MR). Papel da operação do pedido original.
        [HttpPost("aplicacoes/{id:guid}/fatias/{codigo}/acoes/{acaoId:guid}/reexecutar")]
        [FeatureFlag("P2")]
        [ProducesResponseType<AcoesPedidasDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Reexecutar(Guid id, string codigo, Guid acaoId, CancellationToken cancellationToken)
            => Aceito(await mediator.Send(new ReexecutarAcaoCommand(id, codigo, acaoId), cancellationToken));

        private IActionResult Aceito(Result<AcoesPedidasDto> resultado)
            => resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);

    }
}
