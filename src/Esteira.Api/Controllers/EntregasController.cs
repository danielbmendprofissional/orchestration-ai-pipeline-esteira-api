using Esteira.Application.Entregas.Execucoes;
using Esteira.Api.Erros;
using Esteira.Api.Features;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Backups;
using Esteira.Application.Entregas.Cancelamento;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Notas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Entregas.Rollback;
using Esteira.Domain.Common.Resultados;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Esteira.Api.Controllers
{
    // E1b (tela da Entrega). Desligada, a rota nem casa (404 de rota). Controller fino: o ResultadoFilter traduz o Result em HTTP.
    [ApiController]
    [FeatureFlag("E1b")]
    [Route("api/v1/entregas")]
    public class EntregasController(IMediator mediator) : ControllerBase
    {
        [HttpGet("{id:guid}")]
        [ProducesResponseType<EntregaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<EntregaDto>> Obter(Guid id, CancellationToken cancellationToken)
            => await mediator.Send(new ObterEntregaQuery(id), cancellationToken);

        // X4.2: os 3 backups pré-publicação mais recentes da Aplicação da Entrega. Qualquer papel na Aplicação ou MOR lê; sem papel e
        // inexistente respondem o mesmo 404. Features:X4 desligada: 404.
        [HttpGet("{entregaId:guid}/backups")]
        [FeatureFlag("X4")]
        [ProducesResponseType<IReadOnlyList<BackupDaEntregaDto>>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<IReadOnlyList<BackupDaEntregaDto>>> ListarBackups(Guid entregaId, CancellationToken cancellationToken)
            => await mediator.Send(new ListarBackupsQuery(entregaId), cancellationToken);

        // Campo anulável de propósito: a ausência cai em `aprovacao.corpo-invalido` (422), não em 400 de binding.
        public sealed record MotivoRequest(string? Motivo);

        // E3 (Features:E3 liga só estas rotas). qa|hml na rota; o resto não casa (404). Corpo opcional em aprovar/confirmar.
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/etapas/{etapa:regex(^(qa|hml)$)}/aprovar")]
        [FeatureFlag("E3")]
        [ProducesResponseType<EtapaDecididaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<EtapaDecididaDto>> Aprovar(
            Guid entregaId, Guid fluxoId, string etapa, [FromBody] MotivoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new AprovarEtapaCommand(entregaId, fluxoId, etapa, corpo?.Motivo), cancellationToken);

        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/etapas/{etapa:regex(^(qa|hml)$)}/reprovar")]
        [FeatureFlag("E3")]
        [ProducesResponseType<EtapaDecididaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<EtapaDecididaDto>> Reprovar(
            Guid entregaId, Guid fluxoId, string etapa, [FromBody] MotivoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new ReprovarEtapaCommand(entregaId, fluxoId, etapa, corpo?.Motivo), cancellationToken);

        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/etapas/prd/confirmar")]
        [FeatureFlag("E3")]
        [ProducesResponseType<EtapaDecididaDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<EtapaDecididaDto>> Confirmar(
            Guid entregaId, Guid fluxoId, [FromBody] MotivoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new ConfirmarProducaoCommand(entregaId, fluxoId, corpo?.Motivo), cancellationToken);

        // E4.3: Substituir (hml). Fluxo da fila toma o hml e o ocupante vira Superado. Publicador ou MOR; 404 igual para sem papel e inexistente.
        // E4.7 (critério 24): corpo `{motivo}` obrigatório (não vazio após trim), senão 400 fluxo.motivo-obrigatorio; vai na auditoria.
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/substituir")]
        [FeatureFlag("E4")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<Result> Substituir(Guid entregaId, Guid fluxoId, [FromBody] MotivoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new SubstituirFluxoCommand(entregaId, fluxoId, corpo?.Motivo), cancellationToken);

        // E6.2: corpos anuláveis de propósito (a ausência cai em 400 cancelamento.destino-invalido / cancelamento.motivo-invalido, não em 400 de binding).
        public sealed record CancelarFluxoRequest(string? Destino, string? Motivo, string? Escopo);

        public sealed record CancelarEntregaRequest(string? Destino, string? Motivo);

        // E6.2: Cancelar Fluxo (Publicador ou MOR; 404 igual para sem papel e inexistente, 403 só com papel sem a ação). `escopo` (`entrega-inteira`|`desvincular`)
        // é obrigatório só se a Entrega tem outro Fluxo vivo (422 cancelamento.escopo-obrigatorio). 409 cancelamento.fluxo-invalido (inclui prd em execução)
        // e cancelamento.dependente. Sob `Features:E6` (e `Features:E4`).
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/cancelar")]
        [FeatureFlag("E4")]
        [FeatureFlag("E6")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> CancelarFluxo(Guid entregaId, Guid fluxoId, [FromBody] CancelarFluxoRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new CancelarFluxoCommand(entregaId, fluxoId, corpo?.Destino, corpo?.Motivo, corpo?.Escopo), cancellationToken);
            return resultado.IsSuccess ? Accepted() : new ObjectResult(resultado);
        }

        // E6.2: cancela a Entrega inteira (todos os Fluxos vivos, mesmo destino e motivo). Mesmas permissões e erros do Cancelar Fluxo, sem escopo.
        [HttpPost("{entregaId:guid}/cancelar")]
        [FeatureFlag("E4")]
        [FeatureFlag("E6")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> CancelarEntrega(Guid entregaId, [FromBody] CancelarEntregaRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new CancelarEntregaCommand(entregaId, corpo?.Destino, corpo?.Motivo), cancellationToken);
            return resultado.IsSuccess ? Accepted() : new ObjectResult(resultado);
        }

        // E6.3: corpo anulável de propósito (a ausência cai em 400 rollback.motivo-invalido, não em 400 de binding).
        public sealed record RollbackRequest(string? Motivo, bool? IgnorarContract, string? MotivoContract);

        // E6.3: Rollback de produção de um Fluxo (só `producao`, prd concluida ou falhou, não revertido) para o Artefato anterior do Projeto.
        // Publicador ou MOR (404 igual para sem papel e inexistente, 403 só com papel sem a ação); motivo 10 a 2000. 409: rollback.fluxo-invalido,
        // rollback.sem-versao-anterior, rollback.ja-em-rollback, rollback.contract-aplicado (cita Fatia e Fluxo), rollback.dependente-ligado.
        // `ignorarContract` + `motivoContract` só para o MOR (403 rollback.ignorar-contract-so-mor). Sob `Features:E6` (e `Features:E4`).
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/rollback")]
        [FeatureFlag("E4")]
        [FeatureFlag("E6")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> PedirRollback(Guid entregaId, Guid fluxoId, [FromBody] RollbackRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new PedirRollbackCommand(entregaId, fluxoId, corpo?.Motivo, corpo?.IgnorarContract, corpo?.MotivoContract), cancellationToken);
            return resultado.IsSuccess ? Accepted() : new ObjectResult(resultado);
        }

        // E6.3: Voltar a Entrega: um Rollback por Fluxo publicado, o front antes da API. Mesmo corpo, permissões e erros; se algum Projeto não pode, 409 e nada é gravado.
        [HttpPost("{entregaId:guid}/rollback")]
        [FeatureFlag("E4")]
        [FeatureFlag("E6")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> VoltarEntrega(Guid entregaId, [FromBody] RollbackRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new VoltarEntregaCommand(entregaId, corpo?.Motivo, corpo?.IgnorarContract, corpo?.MotivoContract), cancellationToken);
            return resultado.IsSuccess ? Accepted() : new ObjectResult(resultado);
        }

        // E6.4: Reexecutar o rollback que falhou (tentativa + 1, Ação nova com chave nova). Sem corpo. Publicador ou MOR (404 igual para sem papel e
        // inexistente, 403 só com papel sem a ação). 409 rollback.reexecucao-invalida se o rollback do Fluxo não está `falhou`. Sob `Features:E6` (e `Features:E4`).
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/rollback/reexecutar")]
        [FeatureFlag("E4")]
        [FeatureFlag("E6")]
        [ProducesResponseType(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> ReexecutarRollback(Guid entregaId, Guid fluxoId, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new ReexecutarRollbackCommand(entregaId, fluxoId), cancellationToken);
            return resultado.IsSuccess ? Accepted() : new ObjectResult(resultado);
        }

        // Corpo opcional do Reexecutar (E4.8): `reconstruir: true` pede "Reexecutar reconstruindo a imagem" (Aprovador técnico ou MOR).
        public sealed record ReexecutarRequest(bool? Reconstruir);

        // E4.5: Reexecutar a Etapa que falhou. qa/hml: Aprovador técnico; prd: Publicador; MOR em todas.
        // E4.8: com evidência de build reaproveita a imagem, salvo `reconstruir: true`: exige poder reexecutar a Etapa E ser Aprovador técnico ou MOR
        // (na prd: Publicador + Aprovador técnico, ou MOR; só um dos dois papéis recebe 403).
        // 404 igual para sem papel e inexistente; 403 só com papel sem a ação; 409 etapa.reexecucao-invalida fora de `falhou`.
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/etapas/{etapa:regex(^(qa|hml|prd)$)}/reexecutar")]
        [FeatureFlag("E4")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<Result> Reexecutar(Guid entregaId, Guid fluxoId, string etapa, [FromBody] ReexecutarRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new ReexecutarEtapaCommand(entregaId, fluxoId, etapa, corpo?.Reconstruir ?? false), cancellationToken);

        // Campo anulável de propósito: ausência e valor fora do enum caem em 400 (fluxo.tipo-invalido), não em erro de binding.
        public sealed record TipoDaMudancaRequest(string? Tipo);

        // E4b.3: corrige o tipo da mudança (minor|major) antes de confirmar a produção. Publicador ou MOR; 404 igual para sem papel e inexistente;
        // 409 fluxo.tipo-travado com a produção confirmada, número gravado, Fluxo Superado ou Entrega encerrada.
        [HttpPut("{entregaId:guid}/fluxos/{fluxoId:guid}/tipo-da-mudanca")]
        [FeatureFlag("E4")]
        [FeatureFlag("E4b")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status400BadRequest)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<Result> AlterarTipoDaMudanca(Guid entregaId, Guid fluxoId, [FromBody] TipoDaMudancaRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new AlterarTipoDaMudancaCommand(entregaId, fluxoId, corpo?.Tipo), cancellationToken);

        // E4b.6: reaplica o rótulo da versão que falhou (nova Ação `rotular`, tentativa + 1). Publicador ou MOR; 404 igual para sem papel e inexistente;
        // 409 rotulo.reaplicacao-invalida fora do estado `falhou` (ou no segundo clique).
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/rotulo/reaplicar")]
        [FeatureFlag("E4")]
        [FeatureFlag("E4b")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<Result> ReaplicarRotulo(Guid entregaId, Guid fluxoId, CancellationToken cancellationToken)
            => await mediator.Send(new ReaplicarRotuloCommand(entregaId, fluxoId), cancellationToken);

        // Passos e linhas [ERRO] da pipeline da Etapa (?etapa=) ou do flag de uma Fatia (?fatia=). Quem vê a Entrega vê.
        [HttpGet("{entregaId:guid}/fluxos/{fluxoId:guid}/execucao")]
        [FeatureFlag("E4")]
        [ProducesResponseType<ExecucaoDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<ExecucaoDto>> ObterExecucao(Guid entregaId, Guid fluxoId, [FromQuery] string? etapa, [FromQuery] string? fatia, CancellationToken cancellationToken)
            => await mediator.Send(new ObterExecucaoQuery(new AlvoDaExecucao(entregaId, fluxoId, etapa, fatia)), cancellationToken);

        // Repete só o job que falhou ao registrar o resultado da Liberação; nada é publicado de novo.
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/execucao/registrar")]
        [FeatureFlag("E4")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<Result> RegistrarResultadoDeNovo(Guid entregaId, Guid fluxoId, [FromQuery] string? fatia, CancellationToken cancellationToken)
            => await mediator.Send(new RegistrarResultadoDeNovoCommand(new AlvoDaExecucao(entregaId, fluxoId, null, fatia)), cancellationToken);

        // E5.2: Notas de entrega do Fluxo. Qualquer papel na Aplicação ou MOR lê; sem papel e inexistente respondem o mesmo 404.
        // `estado`: indisponivel (hml não começou) | pendente | pronta. Features:E4 e Features:E5 ligadas, senão 404.
        [HttpGet("{entregaId:guid}/fluxos/{fluxoId:guid}/notas")]
        [FeatureFlag("E4")]
        [FeatureFlag("E5")]
        [ProducesResponseType<NotasDoFluxoDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        public async Task<Result<NotasDoFluxoDto>> ObterNotas(Guid entregaId, Guid fluxoId, CancellationToken cancellationToken)
            => await mediator.Send(new ObterNotasQuery(entregaId, fluxoId), cancellationToken);

        // E5.2: cria as Notas que faltam (nunca sobrescreve). Membro, Aprovador técnico ou MOR; 409 notas.fluxo-sem-hml antes do hml;
        // 503 notas.leitura-indisponivel com o GitLab fora (nada gravado, o Fluxo segue pendente).
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/notas/gerar")]
        [FeatureFlag("E4")]
        [FeatureFlag("E5")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status503ServiceUnavailable)]
        public async Task<Result> GerarNotas(Guid entregaId, Guid fluxoId, CancellationToken cancellationToken)
            => await mediator.Send(new GerarNotasCommand(entregaId, fluxoId), cancellationToken);

        // Anuláveis de propósito: ausência cai em 422 notas.texto-invalido / 409 notas.conflito-de-edicao, não em 400 de binding.
        public sealed record EditarNotaRequest(string? Texto, int? Versao);

        // E5.3: edita o texto da Nota (Origem = editada). Membro, Aprovador técnico ou MOR; 404 igual para sem papel e inexistente; 403 papel
        // insuficiente; 404 notas.nao-encontrada; 409 notas.fluxo-superado; 409 notas.conflito-de-edicao (versão velha ou corrida); 422 notas.texto-invalido.
        [HttpPut("{entregaId:guid}/fluxos/{fluxoId:guid}/notas/{codigoFatia}")]
        [FeatureFlag("E4")]
        [FeatureFlag("E5")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result> EditarNota(
            Guid entregaId, Guid fluxoId, string codigoFatia, [FromBody] EditarNotaRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new EditarNotaCommand(entregaId, fluxoId, codigoFatia, corpo?.Texto, corpo?.Versao), cancellationToken);

        // E5.3: descarta a edição e volta ao texto montado (relê mapa e spec); Origem = gerada, Versao + 1. Mesmos papéis e conflitos da edição;
        // 503 notas.leitura-indisponivel com o GitLab fora (a Nota não muda).
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/notas/{codigoFatia}/regenerar")]
        [FeatureFlag("E4")]
        [FeatureFlag("E5")]
        [ProducesResponseType(StatusCodes.Status204NoContent)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status503ServiceUnavailable)]
        public async Task<Result> RegenerarNota(Guid entregaId, Guid fluxoId, string codigoFatia, CancellationToken cancellationToken)
            => await mediator.Send(new RegenerarNotaCommand(entregaId, fluxoId, codigoFatia), cancellationToken);

        public sealed record AtalhoRequest(string? OrdenadoPor, string? Motivo, bool AceitarBloqueantes, DateOnly? ValidaAte);

        // E3.3: Atalho do Fluxo (Publicador ou MOR). 404 igual para sem papel e inexistente; 403 só com papel sem a ação.
        [HttpPost("{entregaId:guid}/fluxos/{fluxoId:guid}/atalho")]
        [FeatureFlag("E3")]
        [ProducesResponseType<AtalhoDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<AtalhoDto>> Atalho(
            Guid entregaId, Guid fluxoId, [FromBody] AtalhoRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new UsarAtalhoCommand(
                entregaId, fluxoId, corpo?.OrdenadoPor, corpo?.Motivo, corpo?.AceitarBloqueantes ?? false, corpo?.ValidaAte), cancellationToken);

        public sealed record AtalhoDaEntregaRequest(
            string? OrdenadoPor, string? Motivo, bool AceitarBloqueantes, DateOnly? ValidaAte, List<PuloDoFluxo>? Fluxos);

        // Atalho da Entrega: os Fluxos e as etapas escolhidas, tudo ou nada. Mesmas regras e respostas do Atalho de um Fluxo.
        [HttpPost("{entregaId:guid}/atalho")]
        [FeatureFlag("E3")]
        [ProducesResponseType<AtalhoDto>(StatusCodes.Status200OK)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<Result<AtalhoDto>> AtalhoDaEntrega(
            Guid entregaId, [FromBody] AtalhoDaEntregaRequest? corpo, CancellationToken cancellationToken)
            => await mediator.Send(new UsarAtalhoCommand(
                entregaId, Guid.Empty, corpo?.OrdenadoPor, corpo?.Motivo, corpo?.AceitarBloqueantes ?? false, corpo?.ValidaAte,
                corpo?.Fluxos ?? []), cancellationToken);

        // E7.2: corpo anulável de propósito (a ausência da lista cai em `liberacao.corpo-invalido`, 422). Lista vazia = concluir sem liberar nada.
        public sealed record LiberarRequest(List<string>? Fatias, string? Motivo = null, List<ProjetoRetido>? Retidos = null);

        // E7.2 (Features:E7): decide a Liberação da Entrega publicada. Aprovador de negócio ou MOR; 404 igual para sem papel e inexistente.
        [HttpPost("{entregaId:guid}/liberacao")]
        [FeatureFlag("E4")]
        [FeatureFlag("E7")]
        [ProducesResponseType<LiberacaoDecididaDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status422UnprocessableEntity)]
        public async Task<IActionResult> Liberar(Guid entregaId, [FromBody] LiberarRequest? corpo, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new LiberarFatiasCommand(entregaId, corpo?.Fatias, corpo?.Motivo, corpo?.Retidos), cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }

        // E7.3 (Features:E7): reexecuta a Liberação da Fatia em falha-ao-liberar (nova Ação Liberar, tentativa +1). Mesmo papel da decisão.
        [HttpPost("{entregaId:guid}/fatias/{codigoFatia}/liberacao/reexecutar")]
        [FeatureFlag("E4")]
        [FeatureFlag("E7")]
        [ProducesResponseType<LiberacaoDecididaDto>(StatusCodes.Status202Accepted)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status401Unauthorized)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status403Forbidden)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status404NotFound)]
        [ProducesResponseType<RespostaDeErro>(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> ReexecutarLiberacao(Guid entregaId, string codigoFatia, CancellationToken cancellationToken)
        {
            var resultado = await mediator.Send(new ReexecutarLiberacaoCommand(entregaId, codigoFatia), cancellationToken);
            return resultado.IsSuccess ? Accepted(resultado.Value) : new ObjectResult(resultado);
        }
    }
}
