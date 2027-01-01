using Esteira.Domain.Aplicacoes;
using System.Text.Json;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Eventos
{
    // Projeto cadastrado e ativo que o webhook reconheceu pelo caminho. Ids longos para join, GUIDs para o evento.
    public sealed record ProjetoDoWebhook(long ProjetoId, Guid ProjetoPublicId, long AplicacaoId, Guid AplicacaoPublicId);

    // Porta de leitura: o Projeto ativo pelo `project.path_with_namespace` do GitLab; nulo se não cadastrado.
    public interface IProjetoDoWebhookQuery
    {
        Task<ProjetoDoWebhook?> ObterAtivoAsync(string caminho, CancellationToken cancellationToken = default);
    }

    public interface ITratadorDeWebhookGitLab
    {
        // `evento` é o cabeçalho X-Gitlab-Event; `corpo`, o JSON recebido (nunca logado). Sucesso = tratado ou ignorado.
        Task<Result> TratarAsync(string? evento, string corpo, CancellationToken cancellationToken = default);
    }

    // Traduz o Pipeline Hook e o Merge Request Hook (T1.3). O webhook nunca grava agregado novo: conclui a Ação do bot pelo
    // mesmo caminho da consulta periódica (ConclusaoDaAcaoBot), apaga o guardado do Painel e publica no tempo real. O corpo é
    // só lido, nunca logado; o evento sai com identificadores e status, sem texto livre do GitLab.
    public sealed class TratadorDeWebhookGitLab(
        IProjetoDoWebhookQuery projetos,
        IAcaoBotRepositorio acoes,
        ConclusaoDaAcaoBot conclusao,
        IDescarteDoPainel painel,
        IPublicadorDeEventos eventos,
        ILogger<TratadorDeWebhookGitLab> log,
        IEntregaRepositorio? entregas = null,
        IUnitOfWork? unitOfWork = null,
        IOpcoesDaEntrega? opcoes = null,
        TimeProvider? relogio = null,
        Esteira.Application.Entregas.Orquestracao.IOrquestradorDoFluxo? orquestrador = null,
        IDeployRepositorio? deploys = null,
        IConsultasDaOrquestracao? consultas = null,
        IOcupacaoAmbienteRepositorio? ocupacoes = null,
        IOpcoesDaOrquestracao? opcoesDaOrquestracao = null,
        Esteira.Application.Entregas.Liberacao.IControleDeFlags? controleDeFlags = null,
        Esteira.Application.Entregas.Rollback.IRollbackDeProducao? rollbackDeProducao = null,
        Esteira.Application.Entregas.Execucoes.ILeitorDeExecucao? execucoes = null,
        Esteira.Application.Entregas.Execucoes.IProjetoNoGitLabQuery? projetosNoGitLab = null) : ITratadorDeWebhookGitLab
    {
        public const string EventoPipeline = "Pipeline Hook";
        public const string EventoMergeRequest = "Merge Request Hook";

        private const string CodigoPipelineFalhou = "preview.pipeline-falhou";
        private const string CodigoReexecucaoFalhou = "reexecucao.pipeline-falhou";

        private static readonly Erro CorpoInvalido = new(
            "webhook.corpo-invalido", "O corpo do webhook não é um evento válido do GitLab.", TipoErro.Validation);

        public async Task<Result> TratarAsync(string? evento, string corpo, CancellationToken cancellationToken = default)
        {
            if (evento is not (EventoPipeline or EventoMergeRequest))
                return Result.Sucesso();

            try
            {
                using var documento = JsonDocument.Parse(corpo);
                var raiz = documento.RootElement;
                if (raiz.ValueKind != JsonValueKind.Object)
                    return Result.Falha(CorpoInvalido);

                var caminho = Texto(raiz, "project", "path_with_namespace");
                if (string.IsNullOrWhiteSpace(caminho))
                    return Result.Falha(CorpoInvalido);

                // Projeto não cadastrado: mesma resposta de "tratado", para o hook não servir de sonda de cadastro.
                var projeto = await projetos.ObterAtivoAsync(caminho, cancellationToken);
                if (projeto is null)
                    return Result.Sucesso();

                return evento == EventoPipeline
                    ? await PipelineAsync(raiz, projeto, cancellationToken)
                    : await MergeRequestAsync(raiz, projeto, cancellationToken);
            }
            catch (JsonException)
            {
                return Result.Falha(CorpoInvalido);
            }
        }

        private async Task<Result> PipelineAsync(JsonElement raiz, ProjetoDoWebhook projeto, CancellationToken ct)
        {
            if (!raiz.TryGetProperty("object_attributes", out var atributos) || atributos.ValueKind != JsonValueKind.Object
                || !atributos.TryGetProperty("id", out var idJson) || !idJson.TryGetInt64(out var pipelineId))
                return Result.Falha(CorpoInvalido);

            var status = Texto(atributos, "status") ?? string.Empty;

            // Conclui antes de publicar: quando o front recebe o evento, a Ação já está gravada.
            await ConcluirAcaoAsync(projeto, pipelineId, status, ct);
            await SoltarReexecucaoAsync(projeto, pipelineId, status, ct);
            await FalharSemAberturaAsync(projeto, pipelineId, status, ct);

            await eventos.PublicarAsync(new PipelineAtualizada(
                projeto.AplicacaoPublicId, projeto.ProjetoPublicId, pipelineId, status,
                Texto(atributos, "ref") ?? string.Empty, Texto(atributos, "sha") ?? string.Empty), ct);

            // E7.3: pipeline da Ação `liberar` (id guardado nela): conclui a Ação e o flag/Fatia; nunca toca Etapa, ocupação nem Deploy.
            var liberacao = await AplicarNaLiberacaoAsync(projeto, pipelineId, status, ct);
            if (!liberacao.IsSuccess)
                return Result.Falha([.. liberacao.Errors]);
            if (liberacao.Value)
                return Result.Sucesso();

            // E6.4: pipeline da Ação `reverter` (id guardado nela): conclui a Ação e o Rollback; nunca toca Etapa, ocupação nem Deploy.
            var rollback = await AplicarNoRollbackAsync(projeto, pipelineId, status, ct);
            if (!rollback.IsSuccess)
                return Result.Falha([.. rollback.Errors]);
            if (rollback.Value)
                return Result.Sucesso();

            // E4b.5: pipeline do `rotulo` (id guardado na Ação `rotular`): só grava o resultado no Fluxo; nunca toca Etapa, ocupação nem Entrega.
            if (await AplicarNoRotuloAsync(projeto, pipelineId, status, Texto(atributos, "finished_at"), ct))
                return Result.Sucesso();

            // Pipeline filha (um Destino): atualiza só o Deploy; o estado da Etapa vem da pipeline mãe, que espera a filha.
            // Sem E4 ou sem Deploy do Destino, a pipeline segue o caminho da E1b: se é a da Etapa, atualiza a Etapa.
            var tratadaNoDeploy = OrigemDaFilha(raiz) is { } mae && await AplicarNoDeployAsync(projeto, mae, pipelineId, status, atributos, ct);
            if (!tratadaNoDeploy)
                await AplicarNaEtapaAsync(projeto, pipelineId, status, Texto(atributos, "finished_at"), ct);

            return Result.Sucesso();
        }

        private const string CodigoLiberacaoFalhou = "liberacao.pipeline-falhou";
        private const string CodigoFlagFalhou = "flag.pipeline-falhou";

        // E7.3 (critérios 11 e 12): devolve true quando a pipeline é de uma Ação `liberar` (tratada aqui, com ou sem gravação). O fim da pipeline muda o
        // flag, a Fatia e a Entrega (IControleDeFlags) e confirma/falha a Ação na MESMA gravação; reentrega (Ação já fora de executando) não repete.
        // Perder a corrida para outro webhook descarta tudo e responde sem erro. Falha inesperada (banco etc.) descarta tudo e devolve 503: o GitLab
        // reentrega e o tratamento é idempotente (Ação ainda `executando` repete; já concluída não).
        private async Task<Result<bool>> AplicarNaLiberacaoAsync(ProjetoDoWebhook projeto, long pipelineId, string status, CancellationToken ct)
        {
            if (opcoesDaOrquestracao?.E7Ligada != true || controleDeFlags is null || entregas is null || unitOfWork is null)
                return Result<bool>.Sucesso(false);

            var sucesso = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
            var falha = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase);
            try
            {
                var acao = await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.Liberar, ct)
                    ?? await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.AplicarFlags, ct);
                if (acao?.FluxoId is not { } fluxoId)
                    return Result<bool>.Sucesso(false);
                // O job que só registrava o resultado passou no retry: sai o aviso.
                if (sucesso && acao.Estado == EstadoAcaoBot.Confirmada && acao.CodigoErro == AcaoBotEntity.ResultadoNaoRegistrado)
                {
                    acao.ConfirmarRegistro((relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime);
                    await unitOfWork.CommitAsync();
                    return Result<bool>.Sucesso(true);
                }
                if ((!sucesso && !falha) || acao.Estado != EstadoAcaoBot.Executando)
                    return Result<bool>.Sucesso(true);

                // Deploy e smoke passaram e só o registro falhou: a Fatia fica como a pipeline a deixou, com aviso.
                if (falha && await SoORegistroFalhouAsync(projeto, pipelineId, ct))
                {
                    acao.MarcarResultadoNaoRegistrado();
                    (sucesso, falha) = (true, false);
                }

                var fim = await controleDeFlags.AoFimDaPipelineAsync(acao, sucesso, ct);
                if (!fim.IsSuccess)
                {
                    log.LogWarning("Pipeline {Pipeline}: o fim da liberação foi recusado ({Codigo}); nada gravado.", pipelineId, fim.Errors.FirstOrDefault()?.Code);
                    unitOfWork.DescartarRastreamento();
                    return Result<bool>.Sucesso(true);
                }

                var concluida = sucesso
                    ? await conclusao.ConfirmarAsync(acao, ct, OrigemAuditoria.Pipeline)
                    : await conclusao.FalharAsync(acao, acao.Tipo == TipoAcaoBot.AplicarFlags ? CodigoFlagFalhou : CodigoLiberacaoFalhou, ct, OrigemAuditoria.Pipeline);
                if (concluida.Situacao is not (SituacaoDaExecucao.Concluida or SituacaoDaExecucao.Falhou) || (sucesso && concluida.Situacao != SituacaoDaExecucao.Concluida))
                {
                    unitOfWork.DescartarRastreamento();
                    return Result<bool>.Sucesso(true);
                }

                var achado = await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct);
                if (achado is not null)
                    await eventos.PublicarAsync(new EntregaAtualizada(projeto.AplicacaoPublicId, achado.EntregaPublicId, achado.Fluxo.PublicId,
                        EnumKebab.Texto(EtapaDoFluxo.Prd), EnumKebab.Texto(achado.Fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                unitOfWork.DescartarRastreamento();
                // O conflito pode vir de outra gravação que não é o fim desta pipeline (ex.: o pedido de ler-flags): só é vencedor quem tirou a Ação de executando.
                var atual = await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.Liberar, ct)
                    ?? await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.AplicarFlags, ct);
                if (atual is null || atual.Estado == EstadoAcaoBot.Executando)
                {
                    log.LogWarning("Pipeline {Pipeline}: conflito sem vencedor; webhook devolve 503 para reentrega.", pipelineId);
                    return Result<bool>.Falha(new Erro("webhook.liberacao-indisponivel", "Não foi possível concluir a liberação agora; reentregue o webhook.", TipoErro.Unavailable));
                }
                log.LogInformation("Pipeline {Pipeline}: outra gravação concluiu a liberação antes; o vencedor prevalece.", pipelineId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Pipeline {Pipeline}: falha ao concluir a liberação; webhook devolve 503 para reentrega.", pipelineId);
                unitOfWork.DescartarRastreamento();
                return Result<bool>.Falha(new Erro("webhook.liberacao-indisponivel", "Não foi possível concluir a liberação agora; reentregue o webhook.", TipoErro.Unavailable));
            }

            return Result<bool>.Sucesso(true);
        }

        // Sem conseguir ler a pipeline, vale o que o GitLab disse: falhou.
        private async Task<bool> SoORegistroFalhouAsync(ProjetoDoWebhook projeto, long pipelineId, CancellationToken ct)
        {
            if (execucoes is null || projetosNoGitLab is null || await projetosNoGitLab.ObterAsync(projeto.ProjetoPublicId, ct) is not { } noGitLab)
                return false;

            var lida = await execucoes.LerAsync(noGitLab, pipelineId, ct);
            return lida.IsSuccess && lida.Value.SoORegistroFalhou;
        }

        private const string CodigoRollbackFalhou = "rollback.pipeline-falhou";

        // E6.4 (critério 13): devolve true quando a pipeline é de uma Ação `reverter` (tratada aqui, com ou sem gravação). O fim da pipeline muda o Rollback,
        // o flag e a cadeia (IRollbackDeProducao) e confirma/falha a Ação na MESMA gravação; reentrega (Ação já fora de executando) não repete. Perder a
        // corrida para outro webhook descarta tudo e responde sem erro; falha inesperada descarta tudo e devolve 503 (o GitLab reentrega, idempotente).
        // Nunca toca Etapa, ocupação nem Deploy. Só com Features:E6.
        private async Task<Result<bool>> AplicarNoRollbackAsync(ProjetoDoWebhook projeto, long pipelineId, string status, CancellationToken ct)
        {
            if (opcoesDaOrquestracao?.E6Ligada != true || rollbackDeProducao is null || entregas is null || unitOfWork is null)
                return Result<bool>.Sucesso(false);

            var sucesso = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
            var falha = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase);
            try
            {
                var acao = await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.Reverter, ct);
                if (acao?.FluxoId is not { } fluxoId)
                    return Result<bool>.Sucesso(false);
                if ((!sucesso && !falha) || acao.Estado != EstadoAcaoBot.Executando)
                    return Result<bool>.Sucesso(true);

                var fim = await rollbackDeProducao.AoFimDaPipelineAsync(acao, sucesso, ct);
                if (!fim.IsSuccess)
                {
                    log.LogWarning("Pipeline {Pipeline}: o fim do rollback foi recusado ({Codigo}); nada gravado.", pipelineId, fim.Errors.FirstOrDefault()?.Code);
                    unitOfWork.DescartarRastreamento();
                    return Result<bool>.Sucesso(true);
                }

                var concluida = sucesso
                    ? await conclusao.ConfirmarAsync(acao, ct, OrigemAuditoria.Pipeline)
                    : await conclusao.FalharAsync(acao, CodigoRollbackFalhou, ct, OrigemAuditoria.Pipeline);
                if (concluida.Situacao is not (SituacaoDaExecucao.Concluida or SituacaoDaExecucao.Falhou) || (sucesso && concluida.Situacao != SituacaoDaExecucao.Concluida))
                {
                    unitOfWork.DescartarRastreamento();
                    return Result<bool>.Sucesso(true);
                }

                var achado = await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct);
                if (achado is not null)
                    await eventos.PublicarAsync(new EntregaAtualizada(projeto.AplicacaoPublicId, achado.EntregaPublicId, achado.Fluxo.PublicId,
                        EnumKebab.Texto(EtapaDoFluxo.Prd), EnumKebab.Texto(achado.Fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                unitOfWork.DescartarRastreamento();
                // Só é vencedor quem tirou a Ação de executando; conflito de outra gravação (sem vencedor) pede reentrega.
                var atual = await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.Reverter, ct);
                if (atual is null || atual.Estado == EstadoAcaoBot.Executando)
                {
                    log.LogWarning("Pipeline {Pipeline}: conflito sem vencedor no rollback; webhook devolve 503 para reentrega.", pipelineId);
                    return Result<bool>.Falha(new Erro("webhook.rollback-indisponivel", "Não foi possível concluir o rollback agora; reentregue o webhook.", TipoErro.Unavailable));
                }
                log.LogInformation("Pipeline {Pipeline}: outra gravação concluiu o rollback antes; o vencedor prevalece.", pipelineId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Pipeline {Pipeline}: falha ao concluir o rollback; webhook devolve 503 para reentrega.", pipelineId);
                unitOfWork.DescartarRastreamento();
                return Result<bool>.Falha(new Erro("webhook.rollback-indisponivel", "Não foi possível concluir o rollback agora; reentregue o webhook.", TipoErro.Unavailable));
            }

            return Result<bool>.Sucesso(true);
        }

        // E4b.5: devolve true quando a pipeline é de uma Ação `rotular` (tratada aqui, com ou sem gravação). Nada devolve erro ao webhook.
        private async Task<bool> AplicarNoRotuloAsync(ProjetoDoWebhook projeto, long pipelineId, string status, string? finishedAt, CancellationToken ct)
        {
            if (opcoesDaOrquestracao?.E4bLigada != true || entregas is null || unitOfWork is null)
                return false;

            var sucesso = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
            var falha = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase);
            try
            {
                var acao = await acoes.ObterRotularPorPipelineAsync(projeto.ProjetoId, pipelineId, ct);
                if (acao?.FluxoId is not { } fluxoId)
                    return false;
                if (!sucesso && !falha)
                    return true;

                var eventoEm = LerData(finishedAt) ?? (relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                for (var tentativa = 0; tentativa < 3; tentativa++)
                {
                    var achado = await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct);
                    if (achado is null)
                        return true;

                    var fluxo = achado.Fluxo;
                    // Falha tardia de uma tentativa que o Reaplicar já substituiu não reabre o `falhou` da tentativa atual.
                    if (falha && acao.ChaveIdempotencia != AcaoBotEntity.MontarChaveDeFluxo(acao.AplicacaoId, fluxo.Id, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, fluxo.TentativasDeRotulo))
                        return true;
                    var antes = (fluxo.RotuladoEm, fluxo.RotuloFalhouEm);
                    _ = sucesso ? fluxo.RegistrarRotuloAplicado(eventoEm) : fluxo.RegistrarRotuloFalhou(eventoEm);
                    if ((fluxo.RotuladoEm, fluxo.RotuloFalhouEm) == antes)
                        return true;

                    try
                    {
                        await unitOfWork.SaveChangesAsync();
                    }
                    catch (ConcorrenciaOtimistaException)
                    {
                        // Outra gravação levou o Fluxo (Reaplicar, outro webhook): descarta, relê o vencedor e decide de novo.
                        unitOfWork.DescartarRastreamento();
                        continue;
                    }

                    await eventos.PublicarAsync(new EntregaAtualizada(projeto.AplicacaoPublicId, achado.EntregaPublicId, fluxo.PublicId,
                        EnumKebab.Texto(EtapaDoFluxo.Prd), EnumKebab.Texto(fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
                    return true;
                }

                log.LogInformation("Pipeline {Pipeline}: conflito repetido ao gravar o resultado do rotulo; o vencedor prevalece.", pipelineId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Pipeline {Pipeline}: falha ao gravar o resultado do rotulo; webhook segue sem erro.", pipelineId);
            }

            return true;
        }

        // `source_pipeline.pipeline_id` do Pipeline Hook de uma pipeline filha: o id da pipeline mãe.
        private static long? OrigemDaFilha(JsonElement raiz)
            => raiz.TryGetProperty("source_pipeline", out var origem) && origem.ValueKind == JsonValueKind.Object
                && origem.TryGetProperty("pipeline_id", out var id) && id.TryGetInt64(out var mae) ? mae : null;

        // E4 (critério 17): casa a pipeline mãe com a Etapa e o Destino (variável DESTINO da filha) com a linha de Deploy. Nada aqui devolve
        // erro ao webhook. Devolve true quando a pipeline era de um Destino com Deploy (tratada aqui); false (E4 desligada, sem DESTINO ou sem linha) deixa a Etapa tratar.
        private async Task<bool> AplicarNoDeployAsync(ProjetoDoWebhook projeto, long maeId, long filhaId, string status, JsonElement atributos, CancellationToken ct)
        {
            if (orquestrador?.Ativo != true || deploys is null || entregas is null || unitOfWork is null)
                return false;

            try
            {
                var destino = VariavelDaPipeline(atributos, "DESTINO");
                var achada = destino is null ? null : await entregas.ObterEtapaPorPipelineAsync(projeto.ProjetoId, maeId, ct);
                var deploy = achada is null ? null : await deploys.ObterAsync(achada.Etapa.Id, destino!, ct);
                if (achada is null || deploy is null)
                    return false;

                var eventoEm = LerData(Texto(atributos, "finished_at")) ?? (relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                var antes = (deploy.Estado, deploy.PipelineGitLabId);
                var aplicado = deploy.AplicarStatusDaPipeline(status, filhaId, eventoEm);
                if (!aplicado.IsSuccess || (deploy.Estado, deploy.PipelineGitLabId) == antes)
                    return true;

                await unitOfWork.SaveChangesAsync();
                await eventos.PublicarAsync(new EntregaAtualizada(projeto.AplicacaoPublicId, achada.EntregaPublicId, achada.FluxoPublicId,
                    EnumKebab.Texto(achada.Etapa.Etapa), EnumKebab.Texto(achada.Etapa.Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Pipeline {Pipeline}: falha ao aplicar o status ao Deploy; webhook segue sem erro.", filhaId);
            }

            return true;
        }

        // Valor da variável da pipeline em `object_attributes.variables` ([{ key, value }]); nulo se ausente.
        private static string? VariavelDaPipeline(JsonElement atributos, string chave)
        {
            if (!atributos.TryGetProperty("variables", out var variaveis) || variaveis.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var v in variaveis.EnumerateArray())
            {
                if (Texto(v, "key") == chave)
                    return Texto(v, "value");
            }

            return null;
        }

        // O status por Destino vem do webhook da pipeline filha; sem ele, o fim da mãe vale para todos no sucesso e, na falha,
        // só quando há um Destino (com vários não dá para saber qual falhou).
        private async Task EncerrarDeploysAsync(long etapaFluxoId, string status, CancellationToken ct)
        {
            if (deploys is null)
                return;

            var daEtapa = await deploys.ListarDaEtapaAsync(etapaFluxoId, ct);
            if (daEtapa is null || (status != "success" && daEtapa.Count != 1))
                return;

            foreach (var deploy in daEtapa)
                deploy.EncerrarPelaMae(status);
        }

        // E1b: a Etapa só é exibição, então nada aqui devolve erro ao webhook (no-op com log, sem corpo). Casa por id da
        // pipeline e Projeto, nunca por SHA ou ref. Conflito de concorrência: recarrega o vencedor e reaplica uma vez.
        private async Task AplicarNaEtapaAsync(ProjetoDoWebhook projeto, long pipelineId, string status, string? finishedAt, CancellationToken ct)
        {
            if (opcoes?.E1bLigada != true || entregas is null || unitOfWork is null)
                return;

            try
            {
                var achada = await entregas.ObterEtapaPorPipelineAsync(projeto.ProjetoId, pipelineId, ct);
                if (achada is null)
                    return;

                var etapa = achada.Etapa;
                var eventoEm = LerData(finishedAt) ?? (relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime;

                var liberou = false;
                var rotularPedido = false; // a Ação pedida fica rastreada entre as tentativas: pedir de novo duplicaria a chave
                for (var tentativa = 0; tentativa < 3; tentativa++)
                {
                    // Depois do conflito o vencedor pode ter guardado outra pipeline na Etapa (novo esteira-abrir): esta não é mais dela.
                    if (etapa.PipelineGitLabId != pipelineId)
                        return;

                    var antes = (etapa.Estado, etapa.CodigoFalha);
                    var aplicado = etapa.AplicarStatusDaPipeline(status, eventoEm);
                    if (!aplicado.IsSuccess)
                    {
                        log.LogInformation("Pipeline {Pipeline}: Etapa {Etapa} não mudou (no-op): {Codigo}",
                            pipelineId, EnumKebab.Texto(etapa.Etapa), aplicado.Errors.FirstOrDefault()?.Code);
                        return;
                    }
                    if ((etapa.Estado, etapa.CodigoFalha) == antes)
                        return;

                    await EncerrarDeploysAsync(etapa.Id, status, ct);

                    // E4 (critério 10): a prd concluida solta a ocupação da produção (e promove a fila), na mesma gravação da Etapa.
                    // falhou/bloqueada mantêm a ocupação.
                    var emTransacao = false;
                    if (!liberou && tentativa < 2 && orquestrador?.Ativo == true && consultas is not null && etapa.Etapa == EtapaDoFluxo.Prd && etapa.Estado == EstadoEtapa.Concluido)
                    {
                        var pessoaId = await consultas.ObterAbertaPorDoFluxoAsync(etapa.FluxoId, ct);
                        // Só quem ocupa solta: se a produção é de outro Fluxo (ou de ninguém), esta Etapa concluída não mexe na ocupação.
                        var ocupante = ocupacoes is null ? null : await ocupacoes.ObterAsync(projeto.ProjetoId, AmbienteDeploy.Producao, ct);
                        if (pessoaId is { } pessoa && (ocupacoes is null || ocupante?.FluxoId == etapa.FluxoId))
                        {
                            // Corrida: tenta liberar de novo (até 2 vezes; na última rodada só o status), senão a produção ficaria ocupada pelo Fluxo concluído.
                            // O orquestrador descarrega gravações parciais (liberação, fila) antes de reservar: só valem numa transação.
                            // Perdeu a corrida (token/unicidade) ou recusou: desfaz tudo e o webhook segue sem erro (só log).
                            await unitOfWork.BeginTransactionAsync();
                            emTransacao = true;
                            try
                            {
                                var contextoDaOrquestracao = new Esteira.Application.Entregas.Orquestracao.ContextoDaOrquestracao(projeto.AplicacaoId, pessoa, OrigemAuditoria.Pipeline);
                                // X8: entre a conferência acima e a releitura do AoLiberarAsync o ocupante pode ter mudado.
                                var soDesteFluxo = ocupacoes is null ? contextoDaOrquestracao : contextoDaOrquestracao with { SomenteDoFluxo = etapa.FluxoId };
                                var liberada = await orquestrador.AoLiberarAsync(soDesteFluxo, projeto.ProjetoId, AmbienteDeploy.Producao, ct);
                                // E4b.4: a Ação `rotular` entra na mesma gravação (e some junto se a transação desfaz). Falha ao pedi-la é efeito
                                // pós-produção: nunca custa a liberação da produção nem o status da Etapa (só log).
                                if (liberada.IsSuccess)
                                {
                                    var pedidoDoRotulo = await orquestrador.AoConcluirProducaoAsync(contextoDaOrquestracao, etapa.FluxoId, ct);
                                    if (pedidoDoRotulo is { IsSuccess: false })
                                        log.LogWarning("Pipeline {Pipeline}: não pediu a Ação rotular ({Codigo}).", pipelineId, pedidoDoRotulo.Errors.FirstOrDefault()?.Code);
                                }
                                if (!liberada.IsSuccess)
                                {
                                    log.LogWarning("Pipeline {Pipeline}: não liberou a produção ({Codigo}).", pipelineId, liberada.Errors.FirstOrDefault()?.Code);
                                    liberou = true; // recusa definitiva (não é o ocupante, regra): repetir dá o mesmo; grava só o status
                                    await unitOfWork.RollbackAsync();
                                    unitOfWork.DescartarRastreamento();
                                    achada = await entregas.ObterEtapaPorPipelineAsync(projeto.ProjetoId, pipelineId, ct);
                                    if (achada is null)
                                        return;
                                    etapa = achada.Etapa;
                                    continue;
                                }
                            }
                            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
                            {
                                log.LogWarning("Pipeline {Pipeline}: corrida ao liberar a produção ({Tipo}); nada foi gravado.", pipelineId, ex.GetType().Name);
                                await unitOfWork.RollbackAsync();
                                unitOfWork.DescartarRastreamento();
                                achada = await entregas.ObterEtapaPorPipelineAsync(projeto.ProjetoId, pipelineId, ct);
                                if (achada is null)
                                    return;
                                etapa = achada.Etapa;
                                continue;
                            }
                            catch
                            {
                                await unitOfWork.RollbackAsync();
                                throw;
                            }
                        }
                    }

                    // E4b (critério 8): a Ação `rotular` não depende de a ocupação ter sido solta nesta rodada (outro ocupante, última rodada,
                    // liberação recusada ou desfeita): prd concluída com número sempre pede o rótulo, na mesma gravação da Etapa.
                    if (!emTransacao && !rotularPedido && orquestrador?.Ativo == true && consultas is not null && etapa.Etapa == EtapaDoFluxo.Prd && etapa.Estado == EstadoEtapa.Concluido
                        && await consultas.ObterAbertaPorDoFluxoAsync(etapa.FluxoId, ct) is { } quemAbriu)
                    {
                        // Efeito pós-produção: nunca custa o status da Etapa.
                        rotularPedido = true;
                        try
                        {
                            var pedido = await orquestrador.AoConcluirProducaoAsync(
                                new Esteira.Application.Entregas.Orquestracao.ContextoDaOrquestracao(projeto.AplicacaoId, quemAbriu, OrigemAuditoria.Pipeline), etapa.FluxoId, ct);
                            if (pedido is { IsSuccess: false })
                                log.LogWarning("Pipeline {Pipeline}: não pediu a Ação rotular ({Codigo}).", pipelineId, pedido.Errors.FirstOrDefault()?.Code);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            log.LogWarning(ex, "Pipeline {Pipeline}: falha ao pedir a Ação rotular; grava só o status da Etapa.", pipelineId);
                        }
                    }

                    try
                    {
                        await unitOfWork.SaveChangesAsync();
                        if (emTransacao)
                            await unitOfWork.CommitAsync();
                    }
                    catch (Exception ex) when (emTransacao && (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException))
                    {
                        // Perdeu a corrida ao gravar a liberação: desfaz, descarta o rastreamento (liberação/fila desfeitas), relê a Etapa e grava só o status (o resultado não se perde).
                        log.LogWarning("Pipeline {Pipeline}: corrida ao gravar a liberação da produção ({Tipo}); grava só o status da Etapa.", pipelineId, ex.GetType().Name);
                        await unitOfWork.RollbackAsync();
                        unitOfWork.DescartarRastreamento();
                        achada = await entregas.ObterEtapaPorPipelineAsync(projeto.ProjetoId, pipelineId, ct);
                        if (achada is null)
                            return;
                        etapa = achada.Etapa;
                        continue;
                    }
                    catch when (emTransacao)
                    {
                        await unitOfWork.RollbackAsync();
                        throw;
                    }
                    catch (ConcorrenciaOtimistaException)
                    {
                        // Outra gravação (esteira-abrir ou outro webhook) levou a Etapa: relê o vencedor e decide de novo.
                        await entregas.RecarregarAsync(etapa, ct);
                        if (tentativa == 2)
                            log.LogInformation("Pipeline {Pipeline}: conflito repetido na Etapa; o estado do vencedor prevalece.", pipelineId);
                        continue;
                    }

                    await eventos.PublicarAsync(new EntregaAtualizada(projeto.AplicacaoPublicId, achada.EntregaPublicId, achada.FluxoPublicId,
                        EnumKebab.Texto(etapa.Etapa), EnumKebab.Texto(etapa.Estado)), ct);
                    return;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Pipeline {Pipeline}: falha ao aplicar o status à Etapa; webhook segue sem erro.", pipelineId);
            }
        }

        // `finished_at` do GitLab: "2026-11-27 11:00:00 UTC" ou ISO 8601.
        private static DateTime? LerData(string? texto)
        {
            if (string.IsNullOrWhiteSpace(texto))
                return null;
            var limpo = texto.EndsWith(" UTC", StringComparison.Ordinal) ? texto[..^4] : texto;
            return DateTime.TryParse(limpo, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var data)
                ? data
                : null;
        }

        // Só a Ação `abrir-review` em `executando` com esta pipeline. A segunda conclusão (webhook + consulta) é no-op: a lista
        // só traz `executando`, a transição inválida volta como Result e o conflito do banco é engolido aqui.
        private async Task ConcluirAcaoAsync(ProjetoDoWebhook projeto, long pipelineId, string status, CancellationToken ct)
        {
            var verde = string.Equals(status, "success", StringComparison.OrdinalIgnoreCase);
            var vermelho = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase);
            if (!verde && !vermelho)
                return;

            var emExecucao = await acoes.ListarEmExecucaoPorTipoAsync(TipoAcaoBot.AbrirReview, ct);
            var acao = emExecucao.FirstOrDefault(a => a.ProjetoId == projeto.ProjetoId && a.PipelineId == pipelineId);
            if (acao is null)
                return;

            try
            {
                if (verde)
                    await conclusao.ConfirmarAsync(acao, ct, OrigemAuditoria.Pipeline);
                else
                    await conclusao.FalharAsync(acao, CodigoPipelineFalhou, ct, OrigemAuditoria.Pipeline);
            }
            catch (ConcorrenciaOtimistaException)
            {
                log.LogInformation("Ação {Acao}: já concluída por outro caminho; webhook ignorado.", acao.PublicId);
            }
        }

        // E4 (review): a pipeline criada por uma Reexecução que termina failed/canceled antes de o esteira-abrir levá-la à Etapa nunca atualizará a
        // Etapa (que ainda guarda a pipeline antiga); a Ação `reexecutar` Confirmada vira Falhou e a Etapa pode ser reexecutada de novo.
        // Nada aqui devolve erro ao webhook; o prazo da trava no orquestrador cobre a falha desta gravação.
        private async Task SoltarReexecucaoAsync(ProjetoDoWebhook projeto, long pipelineId, string status, CancellationToken ct)
        {
            var ruim = string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase);
            if (!ruim || orquestrador?.Ativo != true || unitOfWork is null)
                return;

            try
            {
                var acao = await acoes.ObterReexecucaoConfirmadaPorPipelineAsync(projeto.ProjetoId, pipelineId, ct);
                if (acao is null || !acao.SoltarReexecucao(CodigoReexecucaoFalhou, (relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime).IsSuccess)
                    return;

                await unitOfWork.SaveChangesAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Pipeline {Pipeline}: falha ao soltar a trava da Reexecução; webhook segue sem erro.", pipelineId);
            }
        }

        // A Etapa só passa a ter pipeline quando o esteira-abrir chega. Se a pipeline que o bot disparou termina failed/canceled antes disso
        // (runner, rede, variável faltando), a Etapa ficaria nao-iniciado para sempre, sem Reexecutar: vai a falhou aqui.
        // Nada aqui devolve erro ao webhook; a consulta periódica tenta de novo.
        private async Task FalharSemAberturaAsync(ProjetoDoWebhook projeto, long pipelineId, string status, CancellationToken ct)
        {
            var cancelada = string.Equals(status, "canceled", StringComparison.OrdinalIgnoreCase);
            if ((!cancelada && !string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                || orquestrador?.Ativo != true || entregas is null || unitOfWork is null)
                return;

            try
            {
                var acao = await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.DispararFluxo, ct)
                    ?? await acoes.ObterPorPipelineAsync(projeto.ProjetoId, pipelineId, TipoAcaoBot.Promover, ct);
                if (acao is not { Estado: EstadoAcaoBot.Confirmada, FluxoId: { } fluxoId, Ambiente: { } ambiente })
                    return;

                var alvo = await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct);
                if (alvo is null || !alvo.Fluxo.Vivo)
                    return;

                var etapa = alvo.Fluxo.Etapa(ambiente switch
                {
                    AmbienteDeploy.Qa => EtapaDoFluxo.Qa,
                    AmbienteDeploy.Hml => EtapaDoFluxo.Hml,
                    _ => EtapaDoFluxo.Prd
                });
                if (etapa.Estado == EstadoEtapa.Falhou
                    || !etapa.FalharNoDisparo((relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime,
                        cancelada ? "pipeline.cancelada" : "pipeline.falhou").IsSuccess)
                    return;

                await unitOfWork.SaveChangesAsync();
                await eventos.PublicarAsync(new EntregaAtualizada(projeto.AplicacaoPublicId, alvo.EntregaPublicId, alvo.Fluxo.PublicId,
                    EnumKebab.Texto(etapa.Etapa), EnumKebab.Texto(etapa.Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Pipeline {Pipeline}: falha ao marcar a Etapa que não abriu.", pipelineId);
                unitOfWork.DescartarRastreamento();
            }
        }

        private async Task<Result> MergeRequestAsync(JsonElement raiz, ProjetoDoWebhook projeto, CancellationToken ct)
        {
            var branch = raiz.TryGetProperty("object_attributes", out var atributos) && atributos.ValueKind == JsonValueKind.Object
                ? Texto(atributos, "source_branch")
                : null;

            // Para a próxima leitura do Painel ser fresca, sem esperar os 60 s do guardado.
            await painel.DescartarAsync(projeto.AplicacaoPublicId.ToString(), ct);
            await eventos.PublicarAsync(new FatiasMudaram(projeto.AplicacaoPublicId, CodigoDaFatia(branch)), ct);
            return Result.Sucesso();
        }

        // `feature/<fatia minúscula>-<slug>` vira o código do mapa com a primeira letra maiúscula (t1 -> T1, p2b -> P2b).
        private static string? CodigoDaFatia(string? branch)
        {
            var codigo = LeitorDeBranch.Ler(branch)?.Codigo;
            return string.IsNullOrEmpty(codigo) ? null : char.ToUpperInvariant(codigo[0]) + codigo[1..];
        }

        private static string? Texto(JsonElement elemento, params string[] caminho)
        {
            foreach (var parte in caminho)
            {
                if (elemento.ValueKind != JsonValueKind.Object || !elemento.TryGetProperty(parte, out elemento))
                    return null;
            }

            return elemento.ValueKind == JsonValueKind.String ? elemento.GetString() : null;
        }
    }
}
