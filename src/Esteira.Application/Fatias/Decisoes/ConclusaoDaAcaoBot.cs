using Esteira.Application.Common.Extensions;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Fatias.Decisoes
{
    // Conclusão compartilhada de uma Ação do bot: confirma (republica dependentes, grava o estado e, no aprovar/reprovar,
    // dispara o preview-destroy) ou falha. Usada pelo executor e pela consulta periódica da pipeline do `abrir-review`.
    public sealed class ConclusaoDaAcaoBot(
        IAcaoBotRepositorio acoes,
        IAplicacaoRepositorio aplicacoes,
        IProjetoRepositorio projetos,
        IGitLab gitlab,
        RegistrarProgressoDaAcao progresso,
        IPublishEndpoint publicador,
        ILogger<ConclusaoDaAcaoBot> log,
        IEntregaRepositorio? entregas = null,
        IUnitOfWork? uow = null,
        TimeProvider? relogio = null,
        Esteira.Application.Entregas.Rollback.IRollbackDeProducao? rollbackDeProducao = null)
    {
        private const string RefPrincipal = "main";
        private const string IndiceDaChaveDaAcao = "IX_AcaoBot_ChaveIdempotencia";

        // E4 review r10: a pipeline que o executor acabou de criar não deve rodar (o Atalho pulou o qa na janela): grava a Ação `cancelar-pipeline`
        // dela (outbox, mesmo SaveChanges do UnitOfWork). Idempotente pela chave: já pedida, não repete.
        public async Task PedirCancelamentoDaPipelineAsync(AcaoBotEntity origem, long pipelineId, CancellationToken ct = default)
        {
            if (origem.FluxoId is not { } fluxoId || origem.Ambiente is not { } ambiente || uow is null || relogio is null)
                return;

            var cancelar = AcaoBotEntity.CriarDeFluxo(origem.AplicacaoId, origem.ProjetoId, fluxoId, TipoAcaoBot.CancelarPipeline, ambiente, 0,
                origem.PedidaPorPessoaId, relogio.GetUtcNow().UtcDateTime, null, pipelineId);
            if (!cancelar.IsSuccess || await acoes.ObterPorChaveAsync(cancelar.Value.ChaveIdempotencia, ct) is not null)
                return;

            cancelar.Value.RegistrarPipeline(pipelineId);
            await acoes.AdicionarAsync(cancelar.Value, ct);
            await publicador.Publish(
                new AcaoBotPedida(cancelar.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.CancelarPipeline), string.Empty, cancelar.Value.ChaveIdempotencia), ct);
            try
            {
                await uow.SaveChangesAsync();
            }
            catch (ViolacaoDeUnicidadeException violacao) when (violacao.Restricao == IndiceDaChaveDaAcao)
            {
                // Outra execução pediu o mesmo cancelamento (mesma chave) entre a checagem e a gravação: já está pedido. O órfão nunca bloqueia a confirmação.
                // Solta só o que ia ser inserido (a Ação de cancelamento e a mensagem de outbox dela): a Ação e o Fluxo que o executor segura ficam rastreados.
                uow.Descartar(cancelar.Value);
            }
        }

        public async Task<ResultadoDaExecucao> ConfirmarAsync(Guid acaoPublicId, CancellationToken ct = default)
        {
            var acao = await acoes.ObterPorPublicIdAsync(acaoPublicId, ct);
            if (acao is null)
                return ResultadoDaExecucao.NaoEncontrada;

            return await ConfirmarAsync(acao, ct);
        }

        public async Task<ResultadoDaExecucao> ConfirmarAsync(AcaoBotEntity acao, CancellationToken ct = default, OrigemAuditoria origem = OrigemAuditoria.Bot)
        {
            // Republica a mensagem dos dependentes ainda pedidos ANTES de salvar: o outbox do MassTransit grava no
            // mesmo SaveChanges do RegistrarProgressoDaAcao, então a retomada da Ação do front é atômica com a confirmação.
            // Ação do Fluxo (E4) e de hotfix (E3c) não têm Fatia nem dependentes.
            IReadOnlyList<AcaoBotEntity> daFatia = acao.FatiaCodigo is null
                ? []
                : await acoes.ListarDaFatiaAsync(acao.AplicacaoId, acao.FatiaCodigo, ct);
            foreach (var dependente in daFatia.Where(a => a.DependeDeAcaoId == acao.Id && a.Estado == EstadoAcaoBot.Pedida))
                await publicador.Publish(
                    new AcaoBotPedida(dependente.PublicId, EnumKebab.Texto(dependente.Tipo), dependente.FatiaCodigo, dependente.ChaveIdempotencia),
                    ct);

            var confirmada = await progresso.RegistrarAsync(acao.PublicId, EstadoAcaoBot.Confirmada, null, ct, origem);
            if (!confirmada.IsSuccess)
            {
                log.LogWarning("Ação {Acao}: não foi possível confirmar ({Codigo}).", acao.PublicId, confirmada.Errors[0].Code);
                return ResultadoDaExecucao.Falhou(confirmada.Errors[0].Code);
            }

            // Critério 8: depois de aprovar/reprovar confirmada, destrói o preview da Fatia — sempre best-effort. O hotfix (E3c) não tem Fatia nem preview.
            if (acao.Tipo is TipoAcaoBot.Aprovar or TipoAcaoBot.Reprovar && acao.FatiaCodigo is not null)
                await DestruirPreviewsAsync(acao, ct);

            return ResultadoDaExecucao.Concluida;
        }

        public async Task<ResultadoDaExecucao> FalharAsync(Guid acaoPublicId, string codigo, CancellationToken ct = default)
        {
            var acao = await acoes.ObterPorPublicIdAsync(acaoPublicId, ct);
            if (acao is null)
                return ResultadoDaExecucao.NaoEncontrada;

            return await FalharAsync(acao, codigo, ct);
        }

        public async Task<ResultadoDaExecucao> FalharAsync(AcaoBotEntity acao, string codigo, CancellationToken ct = default, OrigemAuditoria origem = OrigemAuditoria.Bot)
        {
            // E4: a Etapa vai a `falhou` na memória ANTES de registrar a Ação, para o SaveChanges único do RegistrarProgressoDaAcao
            // gravar os dois juntos (Ação Falhou + Etapa falhou, atômico).
            if (acao.Tipo is TipoAcaoBot.DispararFluxo or TipoAcaoBot.Promover or TipoAcaoBot.Reexecutar)
                await MarcarEtapaFalhouAsync(acao, ct);

            // E6.4: a Ação `reverter` que falha (sem pipeline ou pelo fim dela) leva o RollbackDoProjeto a `falhou` na mesma gravação, para o Reexecutar
            // valer. Idempotente: o webhook já chamou o fim da pipeline antes.
            if (acao.Tipo == TipoAcaoBot.Reverter && rollbackDeProducao is not null)
                _ = await rollbackDeProducao.AoFimDaPipelineAsync(acao, false, ct);

            var falha = await progresso.RegistrarAsync(acao.PublicId, EstadoAcaoBot.Falhou, codigo, ct, origem);
            if (!falha.IsSuccess)
                log.LogWarning("Ação {Acao}: não foi possível registrar a falha ({Codigo}).", acao.PublicId, falha.Errors[0].Code);

            return ResultadoDaExecucao.Falhou(codigo);
        }

        // E4: disparar-fluxo falhou (definitivo ou tentativas esgotadas): a Etapa do Ambiente vai a `falhou` com acao-bot.falhou
        // (inclusive a prd já confirmada). A ocupação não é tocada (falhou mantém). Só muda a entidade rastreada; quem grava é o
        // SaveChanges da Ação. Perder a corrida da Etapa (token) sobe ConcorrenciaOtimistaException e o consumer reentrega.
        private async Task MarcarEtapaFalhouAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            if (acao.FluxoId is not { } fluxoId || acao.Ambiente is not { } ambiente || entregas is null)
                return;

            var alvo = await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct);
            if (alvo is null)
                return;

            var etapa = alvo.Fluxo.Etapa(ambiente switch
            {
                AmbienteDeploy.Qa => EtapaDoFluxo.Qa,
                AmbienteDeploy.Hml => EtapaDoFluxo.Hml,
                _ => EtapaDoFluxo.Prd
            });

            var marcada = etapa.FalharNoDisparo((relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime);
            if (!marcada.IsSuccess)
                log.LogInformation("Ação {Acao}: a Etapa já não aceita falha de disparo ({Codigo}).", acao.PublicId, marcada.Errors[0].Code);
        }

        // Para cada Projeto Angular da Fatia que teve `abrir-review` (qualquer estado), dispara o `preview-destroy` na
        // `main`. Qualquer falha aqui só vai para o log: nunca falha nem atrasa a Ação (o schedule `limpeza` do template
        // apaga o preview vencido). Não deduplica disparos repetidos — ver Suposições da P2b.3.
        private async Task DestruirPreviewsAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            List<ProjetoEntity> alvos;
            string grupo;
            try
            {
                var aplicacao = await aplicacoes.ObterAsync(acao.AplicacaoId, ct);
                if (aplicacao is null)
                {
                    log.LogWarning("Ação {Acao}: preview-destroy sem Aplicação {Aplicacao}.", acao.PublicId, acao.AplicacaoId);
                    return;
                }

                var daFatia = await acoes.ListarDaFatiaAsync(acao.AplicacaoId, acao.FatiaCodigo, ct);
                var projetosDaAplicacao = await projetos.ProjetosDaAplicacaoAsync(acao.AplicacaoId, ct);
                alvos = daFatia
                    .Where(a => a.Tipo == TipoAcaoBot.AbrirReview)
                    .Select(a => a.ProjetoId).Distinct()
                    .Select(id => projetosDaAplicacao.FirstOrDefault(p => p.Id == id))
                    .Where(p => p is not null && p.Stack == Stack.Angular)
                    .Select(p => p!)
                    .ToList();
                grupo = aplicacao.GrupoGitLabCaminho;
            }
            catch (Exception ex)
            {
                log.LogWarning("Ação {Acao}: preview-destroy não resolvido ({Tipo}).", acao.PublicId, ex.GetType().Name);
                return;
            }

            foreach (var projeto in alvos)
            {
                try
                {
                    await DispararDestruicaoAsync(grupo, projeto.ProjetoGitLabId, acao, ct);
                }
                catch (Exception ex)
                {
                    log.LogWarning("Ação {Acao}: preview-destroy do Projeto {Projeto} falhou ({Tipo}).",
                        acao.PublicId, projeto.ProjetoGitLabId, ex.GetType().Name);
                }
            }
        }

        private async Task DispararDestruicaoAsync(string grupo, long projetoGitLabId, AcaoBotEntity acao, CancellationToken ct)
        {
            var token = await gitlab.CriarTriggerTokenAsync(
                grupo, projetoGitLabId, $"esteira-acao-destroy-{acao.ChaveIdempotencia}", ct);
            if (!token.IsSuccess)
            {
                log.LogWarning("Ação {Acao}: preview-destroy sem trigger token ({Codigo}).", acao.PublicId, token.Errors[0].Code);
                return;
            }

            try
            {
                var variaveis = new Dictionary<string, string>
                {
                    ["PIPELINE_PROCESS"] = "preview-destroy",
                    ["PIPELINE_TITULO"] = $"Apagar o preview — {acao.FatiaCodigo}",
                    ["PREVIEW_FATIA"] = acao.FatiaCodigo.ToLowerInvariant(),
                };
                var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                    grupo, projetoGitLabId, token.Value.Token, RefPrincipal, variaveis, ct);
                if (!pipeline.IsSuccess)
                    log.LogWarning("Ação {Acao}: preview-destroy não disparado ({Codigo}).", acao.PublicId, pipeline.Errors[0].Code);
            }
            finally
            {
                // Apagar em todo caminho, sem o valor do token; falha só vai para o log.
                var apagado = await gitlab.ApagarTriggerTokenAsync(grupo, projetoGitLabId, token.Value.Id, CancellationToken.None);
                if (!apagado.IsSuccess)
                    log.LogWarning("Ação {Acao}: trigger token do preview-destroy não apagado ({Codigo}).",
                        acao.PublicId, apagado.Errors[0].Code);
            }
        }
    }
}
