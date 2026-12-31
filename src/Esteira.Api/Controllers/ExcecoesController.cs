using System.Globalization;
using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Api.Paginacao;
using Esteira.Application.Common.Paginacao;
using Esteira.Application.Excecoes;
using Esteira.Domain.Common.Resultados;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E2b (Exceções do Achado). Controller fino; quem traduz Result em HTTP é o ResultadoFilter. Flag desligada = a rota nem casa (404).
    // Campos do corpo anuláveis de propósito: a ausência cai em `excecao.corpo-invalido` (422). Nenhuma rota é anônima (sessão por padrão).
    [ApiController]
    [FeatureFlag("E2b")]
    [Route("api/v1/excecoes")]
    public class ExcecoesController(IMediator mediator) : ControllerBase
    {
        public sealed record AchadoRequest(string? ChaveDoTipo);

        // `achado.titulo|fonte|regraId|severidade` do corpo são ignorados: a Exceção copia o que a Esteira recebeu.
        public sealed record PedirExcecaoRequest(
            Guid? AplicacaoId, Guid? EntregaId, Guid? FluxoId, AchadoRequest? Achado, string? Tipo, string[]? Ambientes,
            string? ValidaAte, string? Motivo, Guid? RenovaId);

        public sealed record MotivoDaExcecaoRequest(string? Motivo);

        [HttpPost]
        [ProducesResponseType<ExcecaoDetalheDto>(StatusCodes.Status201Created)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Pedir([FromBody] PedirExcecaoRequest corpo, CancellationToken cancellationToken)
        {
            DateOnly? validaAte = DateOnly.TryParseExact(corpo.ValidaAte, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var data) ? data : null;
            var resultado = await mediator.Send(new PedirExcecaoCommand(
                corpo.AplicacaoId, corpo.EntregaId, corpo.FluxoId, corpo.Achado is null ? null : new AchadoDoPedido(corpo.Achado.ChaveDoTipo),
                corpo.Tipo, corpo.Ambientes, validaAte, corpo.Motivo, corpo.RenovaId), cancellationToken);

            return resultado.IsSuccess
                ? Created($"/api/v1/excecoes/{resultado.Value.Id}", resultado.Value)
                : new ObjectResult(resultado);
        }

        public sealed record ExcecaoEmLoteRequest(string? OrdenadoPor, string? Motivo, string? ValidaAte, string[]? Ambientes = null);

        // Lote: só Publicador da Aplicação ou MOR. `etapa` = qa, hml ou prd. Nada é criado em nenhum erro.
        [HttpPost("~/api/v1/entregas/{entregaId:guid}/fluxos/{fluxoId:guid}/etapas/{etapa}/excecoes-em-lote")]
        [ProducesResponseType<ResultadoDoLote>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<ResultadoDoLote>> AceitarEmLote(
            Guid entregaId, Guid fluxoId, string etapa, [FromBody] ExcecaoEmLoteRequest corpo, CancellationToken cancellationToken)
        {
            DateOnly? validaAte = DateOnly.TryParseExact(corpo.ValidaAte, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var data) ? data : null;
            return await mediator.Send(new AceitarExcecaoEmLoteCommand(entregaId, fluxoId, etapa, corpo.OrdenadoPor, corpo.Motivo, validaAte, corpo.Ambientes), cancellationToken);
        }

        // Os tipos que o lote cobriria agora (mesma permissão do POST).
        [HttpGet("~/api/v1/entregas/{entregaId:guid}/fluxos/{fluxoId:guid}/etapas/{etapa}/excecoes-em-lote")]
        [ProducesResponseType<IReadOnlyList<TipoDoLoteDto>>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<IReadOnlyList<TipoDoLoteDto>>> TiposDoLote(
            Guid entregaId, Guid fluxoId, string etapa, CancellationToken cancellationToken)
            => await mediator.Send(new ListarTiposDoLoteQuery(entregaId, fluxoId, etapa), cancellationToken);

        [HttpGet]
        [ProducesResponseType<IReadOnlyList<ExcecaoDto>>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        public async Task<Result<PaginaDto<ExcecaoDto>>> Listar(
            [FromQuery] string? grupo, [FromQuery] Guid? aplicacaoId, [FromQuery] string? busca, CancellationToken cancellationToken)
        {
            var paginacao = Request.ObterPaginacao();
            if (!paginacao.IsSuccess)
                return Result<PaginaDto<ExcecaoDto>>.Falha(paginacao.Errors.ToArray());

            return await mediator.Send(new ListarExcecoesQuery(paginacao.Value, grupo, aplicacaoId, busca), cancellationToken);
        }

        [HttpGet("contagens")]
        [ProducesResponseType<ContagensDeExcecaoDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        public async Task<Result<ContagensDeExcecaoDto>> Contagens(
            [FromQuery] Guid? aplicacaoId, [FromQuery] string? busca, CancellationToken cancellationToken)
            => await mediator.Send(new ContarExcecoesQuery(null, aplicacaoId, busca), cancellationToken);

        [HttpGet("{id:guid}")]
        [ProducesResponseType<ExcecaoDetalheDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<ExcecaoDetalheDto>> Obter(Guid id, CancellationToken cancellationToken)
            => await mediator.Send(new ObterExcecaoQuery(id), cancellationToken);

        [HttpPost("{id:guid}/aprovar")]
        [ProducesResponseType<ExcecaoDetalheDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<ExcecaoDetalheDto>> Aprovar(Guid id, [FromBody] MotivoDaExcecaoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new AprovarExcecaoCommand(id, corpo?.Motivo), cancellationToken);

        [HttpPost("{id:guid}/reprovar")]
        [ProducesResponseType<ExcecaoDetalheDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<ExcecaoDetalheDto>> Reprovar(Guid id, [FromBody] MotivoDaExcecaoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new ReprovarExcecaoCommand(id, corpo?.Motivo), cancellationToken);

        [HttpPost("{id:guid}/revogar")]
        [ProducesResponseType<ExcecaoDetalheDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<ExcecaoDetalheDto>> Revogar(Guid id, [FromBody] MotivoDaExcecaoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new RevogarExcecaoCommand(id, corpo?.Motivo), cancellationToken);

        [HttpPost("{id:guid}/excluir")]
        [ProducesResponseType<ExcecaoDetalheDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<ExcecaoDetalheDto>> Excluir(Guid id, [FromBody] MotivoDaExcecaoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new ExcluirExcecaoCommand(id, corpo?.Motivo), cancellationToken);

        [HttpPost("{id:guid}/cancelar")]
        [ProducesResponseType<ExcecaoDetalheDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<Result<ExcecaoDetalheDto>> Cancelar(Guid id, CancellationToken cancellationToken)
            => await mediator.Send(new CancelarExcecaoCommand(id), cancellationToken);
    }
}
