using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Fatias.Decisoes
{
    public enum SituacaoDaExecucao
    {
        Concluida,
        JaConcluida,
        AguardandoDependencia,
        // A pipeline do preview foi criada (ou já existia); quem conclui é a consulta periódica da pipeline.
        AguardandoPipeline,
        Falhou,
        Transitoria,
        NaoImplementada,
        NaoEncontrada
    }

    // O que o executor devolve ao consumer. Falhou e Transitoria levam o CodigoErro; a diferença é o que o consumer faz:
    // transitória é reentregue (política de retry), definitiva já foi gravada na Ação como falhou.
    public sealed record ResultadoDaExecucao(SituacaoDaExecucao Situacao, string? CodigoErro = null)
    {
        public static ResultadoDaExecucao Concluida { get; } = new(SituacaoDaExecucao.Concluida);
        public static ResultadoDaExecucao JaConcluida { get; } = new(SituacaoDaExecucao.JaConcluida);
        public static ResultadoDaExecucao AguardandoDependencia { get; } = new(SituacaoDaExecucao.AguardandoDependencia);
        public static ResultadoDaExecucao AguardandoPipeline { get; } = new(SituacaoDaExecucao.AguardandoPipeline);
        public static ResultadoDaExecucao NaoImplementada { get; } = new(SituacaoDaExecucao.NaoImplementada);
        public static ResultadoDaExecucao NaoEncontrada { get; } = new(SituacaoDaExecucao.NaoEncontrada);
        public static ResultadoDaExecucao Falhou(string codigo) => new(SituacaoDaExecucao.Falhou, codigo);
        public static ResultadoDaExecucao Transitoria(string codigo) => new(SituacaoDaExecucao.Transitoria, codigo);
    }

    // Executor da Ação do bot (spec P2b, "Consumer de AcaoBotPedida"): lê a Ação, leva pedida -> executando pelo
    // RegistrarProgressoDaAcao e executa no GitLab como o bot do grupo. Mensagem repetida de Ação já fora de
    // pedida/executando não escreve de novo; o estado que o GitLab já mostra (MR merged/closed, marcador da nota)
    // também não se repete. O texto do humano e o token de trigger nunca vão para o log.
    public sealed class ExecutorDeAcaoBot(
        IAcaoBotRepositorio acoes,
        IPessoaRepositorio pessoas,
        IGitLab gitlab,
        RegistrarProgressoDaAcao progresso,
        ContextoGitLabDaAcao contexto,
        ConclusaoDaAcaoBot conclusao,
        IUnitOfWork uow,
        TimeProvider relogio,
        ILogger<ExecutorDeAcaoBot> log,
        IEntregaRepositorio? entregas = null,
        Esteira.Application.Entregas.Rollback.IRollbackRepositorio? rollbacks = null)
    {
        private const string CodigoIndisponivel = "gitlab.indisponivel";
        private const string CodigoNaoCancelavel = "gitlab.nao-cancelavel";
        private const string CodigoMrNaoEstaAberta = "gitlab.mr-nao-esta-aberta";
        private const string CodigoMrNaoEstaFechada = "gitlab.mr-nao-esta-fechada";
        private const string CodigoCiNaoVerde = "gitlab.ci-nao-verde";
        private const string CodigoMergeRecusado = "gitlab.merge-recusado";
        // Defensivo: a Ação aponta para uma Aplicação/Projeto que não existe (invariante de dados quebrada).
        private const string CodigoProjetoNaoEncontrado = "gitlab.projeto-nao-encontrado";
        private const string CodigoSemTriggerToken = "acao-bot.sem-trigger-token";
        private const string CodigoFluxoSemSha = "acao-bot.fluxo-sem-sha";
        private const string CodigoFluxoSemVersao = "acao-bot.fluxo-sem-versao";
        private const string CodigoSemShaAlvo = "acao-bot.sem-sha-alvo";
        private const string CodigoMrDaFatiaNaoEncontrada = "acao-bot.mr-nao-encontrada";
        private const string StatusVerde = "success";
        private const string DescricaoDoToken = "esteira-acao-";
        private static readonly TimeSpan JanelaDeLimpeza = TimeSpan.FromHours(1);

        // Retry (critério 9): o consumer conta as tentativas; transitório na última vira falhou com gitlab.indisponivel
        // (esgotado). Antes do limite devolve Transitoria e a Ação segue executando. Definitivo já falha na hora.
        public async Task<ResultadoDaExecucao> ExecutarAsync(
            Guid acaoPublicId, int tentativa, int tentativasMaximas, CancellationToken cancellationToken = default)
        {
            var resultado = await ExecutarAsync(acaoPublicId, cancellationToken);
            if (resultado.Situacao != SituacaoDaExecucao.Transitoria || tentativa < tentativasMaximas)
                return resultado;

            log.LogWarning("Ação {Acao}: GitLab indisponível depois de {Tentativas} tentativas.", acaoPublicId, tentativa);
            return await conclusao.FalharAsync(acaoPublicId, CodigoIndisponivel, cancellationToken);
        }

        public async Task<ResultadoDaExecucao> ExecutarAsync(Guid acaoPublicId, CancellationToken cancellationToken = default)
        {
            var acao = await acoes.ObterPorPublicIdAsync(acaoPublicId, cancellationToken);
            if (acao is null)
            {
                log.LogWarning("Ação do bot {Acao} da mensagem AcaoBotPedida não existe.", acaoPublicId);
                return ResultadoDaExecucao.NaoEncontrada;
            }

            // Reentrega ou estado terminal: nada a escrever no GitLab (critério 10).
            if (acao.Estado is EstadoAcaoBot.Confirmada or EstadoAcaoBot.Falhou or EstadoAcaoBot.Cancelada)
                return ResultadoDaExecucao.JaConcluida;

            if (acao.Estado == EstadoAcaoBot.Pedida)
            {
                // API primeiro (ADR-0025): a Ação do front só começa com a da API confirmada (critério 11).
                if (acao.DependeDeAcaoId is { } dependeDeId)
                {
                    var dependencia = await acoes.ObterAsync(dependeDeId, cancellationToken);
                    if (dependencia is null || dependencia.Estado != EstadoAcaoBot.Confirmada)
                        return ResultadoDaExecucao.AguardandoDependencia;
                }

                var iniciada = await progresso.RegistrarAsync(acao.PublicId, EstadoAcaoBot.Executando, null, cancellationToken);
                if (!iniciada.IsSuccess)
                {
                    log.LogWarning("Ação {Acao} não pôde ir para executando ({Codigo}).",
                        acaoPublicId, iniciada.Errors[0].Code);
                    return ResultadoDaExecucao.Falhou(iniciada.Errors[0].Code);
                }
            }

            // Daqui em diante o estado é executando — inclusive quando a mensagem foi reentregue no meio (crash).
            return acao.Tipo switch
            {
                TipoAcaoBot.AbrirReview => await ExecutarAbrirReviewAsync(acao, cancellationToken),
                TipoAcaoBot.Aprovar => await ExecutarAprovarAsync(acao, cancellationToken),
                TipoAcaoBot.Reprovar => await ExecutarReprovarAsync(acao, cancellationToken),
                TipoAcaoBot.Reabrir => await ExecutarReabrirAsync(acao, cancellationToken),
                TipoAcaoBot.DispararFluxo => await ExecutarDispararFluxoAsync(acao, cancellationToken),
                TipoAcaoBot.Promover => await ExecutarDispararFluxoAsync(acao, cancellationToken),
                TipoAcaoBot.Reexecutar => await ExecutarDispararFluxoAsync(acao, cancellationToken),
                TipoAcaoBot.ComentarAtalho => await ExecutarComentarAtalhoAsync(acao, cancellationToken),
                TipoAcaoBot.CancelarPipeline => await ExecutarCancelarPipelineAsync(acao, cancellationToken),
                TipoAcaoBot.Rotular => await ExecutarRotularAsync(acao, cancellationToken),
                TipoAcaoBot.Liberar => await ExecutarLiberarAsync(acao, cancellationToken),
                TipoAcaoBot.AplicarFlags => await ExecutarLiberarAsync(acao, cancellationToken),
                // A leitura de flags não é mais pipeline: mensagem antiga na fila só conclui.
                TipoAcaoBot.LerFlags => await conclusao.ConfirmarAsync(acao, cancellationToken),
                TipoAcaoBot.Reverter => await ExecutarReverterAsync(acao, cancellationToken),
                _ => ResultadoDaExecucao.NaoImplementada
            };
        }

        // abrir-review (critérios 5, 7 e 12): no Projeto que não é Angular confirma na hora, sem GitLab; no Angular cria
        // trigger token, dispara a pipeline `preview` na branch da MR e apaga o token em todo caminho. Grava o PipelineId
        // e devolve AguardandoPipeline — a Ação segue `executando` até a consulta ver o fim da pipeline (critério 6).
        private async Task<ResultadoDaExecucao> ExecutarAbrirReviewAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            if (doGitLab.Stack != Stack.Angular)
                return await conclusao.ConfirmarAsync(acao, ct);

            // Retomada (crash depois de criar a pipeline): não cria outra; a consulta conclui a que já existe.
            if (acao.PipelineId is not null)
                return ResultadoDaExecucao.AguardandoPipeline;

            var mr = await gitlab.ObterMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, acao.MrIid, ct);
            if (!mr.IsSuccess)
                return await TratarErroAsync(acao, mr.Errors[0], ct);
            if (!EstaAberta(mr.Value.Estado))
                return await conclusao.FalharAsync(acao, CodigoMrNaoEstaAberta, ct);

            await LimparTriggerTokensAntigosAsync(doGitLab, acao, ct);

            var token = await gitlab.CriarTriggerTokenAsync(
                doGitLab.Grupo, doGitLab.ProjetoGitLabId, $"{DescricaoDoToken}{acao.ChaveIdempotencia}", ct);
            if (!token.IsSuccess)
                return await TratarErroAsync(acao, token.Errors[0], ct);

            try
            {
                var variaveis = new Dictionary<string, string>
                {
                    ["PIPELINE_PROCESS"] = "preview",
                    ["PREVIEW_FATIA"] = acao.FatiaCodigo.ToLowerInvariant(),
                };
                var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                    doGitLab.Grupo, doGitLab.ProjetoGitLabId, token.Value.Token, mr.Value.BranchOrigem, variaveis, ct);
                if (!pipeline.IsSuccess)
                    return await TratarErroAsync(acao, pipeline.Errors[0], ct);

                acao.RegistrarPipeline(pipeline.Value);
                await uow.SaveChangesAsync();
                return ResultadoDaExecucao.AguardandoPipeline;
            }
            finally
            {
                // Apaga o token em todo caminho (sucesso, erro e cancelamento); falha só vai para o log, sem o valor.
                await ApagarTriggerTokenAsync(doGitLab, token.Value.Id, acao);
            }
        }

        // disparar-fluxo (E4.2, critérios 3 e 4): cria a tag `fluxo/<id>` no SHA do Fluxo (idempotente) e dispara a pipeline da tag por
        // trigger token (criado na hora e apagado em todo caminho). A Ação confirma com o PipelineId; reentrega com PipelineId confirma
        // sem disparar de novo. Falha definitiva (a Conclusão leva a Etapa a `falhou`) ou transitória (retry do consumer).
        // E4.3: o mesmo caminho serve ao `promover` (hml e produção: pipeline `promocao` da tag que já existe, ARTEFATO_SHA = SHA do Fluxo)
        // e ao `disparar-fluxo` em produção (Atalho: o Artefato nasce ali, com ATALHO_POR e ATALHO_MOTIVO).
        private async Task<ResultadoDaExecucao> ExecutarDispararFluxoAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            if (acao.Ambiente is not { } ambiente || (acao.Tipo == TipoAcaoBot.DispararFluxo && ambiente == AmbienteDeploy.Hml))
                return ResultadoDaExecucao.NaoImplementada;
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            // E4 review r11: o qa (disparar-fluxo e reexecutar do qa; promover e a produção ficam de fora) é protegido contra o Atalho que pulou a Etapa.
            var doQa = ambiente == AmbienteDeploy.Qa && acao.Tipo is TipoAcaoBot.DispararFluxo or TipoAcaoBot.Reexecutar;

            // Retomada (crash depois de criar a pipeline): não cria outra. O cancelamento da pipeline órfã não é atômico com o registro dela;
            // refaz a checagem antes de confirmar.
            if (acao.PipelineId is { } jaCriada)
            {
                if (doQa && acao.FluxoId is { } fluxoRetomado && entregas is not null && await entregas.QaPuladoNoBancoAsync(fluxoRetomado, ct))
                    await conclusao.PedirCancelamentoDaPipelineAsync(acao, jaCriada, ct);
                return await conclusao.ConfirmarAsync(acao, ct);
            }

            var alvo = acao.FluxoId is { } fluxoId && entregas is not null
                ? await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct)
                : null;
            if (alvo?.Fluxo.Sha is not { } sha)
                return await conclusao.FalharAsync(acao, CodigoFluxoSemSha, ct);

            // Superado antes do disparo (o cancelar-pipeline pode ter sido pedido sem PipelineId): não recria tag nem pipeline de Fluxo morto.
            // E4 review r9: Atalho pulou o qa antes da pipeline sair (nada foi criado ainda): não dispara um qa que ninguém espera.
            if (doQa && alvo.Fluxo.Etapa(EtapaDoFluxo.Qa).Estado == EstadoEtapa.Pulada)
                return await conclusao.ConfirmarAsync(acao, ct);

            // O Atalho pulou o hml antes de o deploy dele sair: não dispara.
            if (ambiente == AmbienteDeploy.Hml && alvo.Fluxo.Etapa(EtapaDoFluxo.Hml).Estado == EstadoEtapa.Pulada)
                return await conclusao.ConfirmarAsync(acao, ct);

            if (!alvo.Fluxo.Vivo)
                return await conclusao.ConfirmarAsync(acao, ct);

            // E4.5: o `reexecutar` repete o que a Etapa pedia: qa dispara o fluxo; hml e prd promovem (prd depois do Atalho dispara o fluxo em production).
            // E4.8: a escolha da imagem vem gravada na Ação (reaproveitar-imagem = `promocao`; reconstruir-imagem = `fluxo`); Ação antiga sem escolha cai na regra por Ambiente.
            var promocao = acao.Tipo == TipoAcaoBot.Promover || (acao.Tipo == TipoAcaoBot.Reexecutar && acao.Comentario switch
            {
                AcaoBotEntity.ReaproveitarImagem => true,
                AcaoBotEntity.ReconstruirImagem => false,
                _ => EhPromocao(alvo.Fluxo, ambiente)
            });

            var tag = $"fluxo/{alvo.Fluxo.PublicId}";
            // A tag nasce no `fluxo` do qa; a promoção a encontra pronta.
            if (!promocao)
            {
                var criouTag = await gitlab.CriarTagAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, tag, sha, ct);
                if (!criouTag.IsSuccess)
                    return await TratarErroAsync(acao, criouTag.Errors[0], ct);
            }

            var token = await gitlab.CriarTriggerTokenAsync(
                doGitLab.Grupo, doGitLab.ProjetoGitLabId, $"{DescricaoDoToken}{acao.ChaveIdempotencia}", ct);
            if (!token.IsSuccess)
                return EhTransitorio(token.Errors[0])
                    ? ResultadoDaExecucao.Transitoria(token.Errors[0].Code)
                    : await conclusao.FalharAsync(acao, CodigoSemTriggerToken, ct);

            try
            {
                var env = ambiente switch { AmbienteDeploy.Qa => "qa", AmbienteDeploy.Hml => "hml", _ => "production" };
                var variaveis = new Dictionary<string, string>
                {
                    ["PIPELINE_PROCESS"] = promocao ? "promocao" : "fluxo",
                    ["PIPELINE_ENV"] = env,
                    ["ENTREGA_ID"] = alvo.EntregaPublicId.ToString(),
                    ["FLUXO_ID"] = alvo.Fluxo.PublicId.ToString(),
                    ["PIPELINE_TITULO"] = Titulo(
                        !promocao && ambiente == AmbienteDeploy.Producao ? "Atalho para produção"
                        : ambiente switch { AmbienteDeploy.Qa => "Publicar no QA", AmbienteDeploy.Hml => "Promover para HML", _ => "Promover para produção" },
                        alvo.Fluxo, ambiente == AmbienteDeploy.Producao),
                };
                variaveis[promocao ? "ARTEFATO_SHA" : "FLUXO_SHA"] = sha;
                // O rótulo X.Y.Z sai na própria pipeline de produção; o `rotular` depois só confere a tag.
                if (ambiente == AmbienteDeploy.Producao && alvo.Fluxo.Versao is { } versaoDaProducao)
                    variaveis["PIPELINE_VERSION"] = versaoDaProducao;

                if (!promocao && ambiente == AmbienteDeploy.Producao)
                {
                    // Atalho: quem ordenou e o motivo ficam na Etapa pulada (hml ou qa; a primeira que tiver).
                    var pulada = new[] { alvo.Fluxo.Etapa(EtapaDoFluxo.Hml), alvo.Fluxo.Etapa(EtapaDoFluxo.Qa) }
                        .FirstOrDefault(e => e.Estado == EstadoEtapa.Pulada && e.PuladaPor is not null);
                    if (pulada is not null)
                    {
                        variaveis["ATALHO_POR"] = pulada.PuladaPor!;
                        variaveis["ATALHO_MOTIVO"] = pulada.PuladaMotivo ?? string.Empty;
                    }
                }
                // Recheca logo antes de criar a pipeline (o Superado pode ter chegado durante a tag e o token, gravado por outra transação: relê do banco); o finally apaga o token.
                // E4 review r9: o Atalho pode ter pulado o qa depois da leitura do Fluxo: relê a Etapa no banco antes de criar a pipeline do qa.
                if (doQa && entregas is not null && await entregas.QaPuladoNoBancoAsync(alvo.Fluxo.Id, ct))
                    return await conclusao.ConfirmarAsync(acao, ct);

                if (!alvo.Fluxo.Operavel || (entregas is not null && await entregas.FluxoSuperadoNoBancoAsync(alvo.Fluxo.Id, ct)))
                    return await conclusao.ConfirmarAsync(acao, ct);

                var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                    doGitLab.Grupo, doGitLab.ProjetoGitLabId, token.Value.Token, tag, variaveis, ct);
                if (!pipeline.IsSuccess)
                    return await TratarErroAsync(acao, pipeline.Errors[0], ct);

                acao.RegistrarPipeline(pipeline.Value);
                await uow.SaveChangesAsync();

                // E4 review r10: o Atalho pode ter pulado o qa entre a releitura e o registro do PipelineId (ele não via pipeline para cancelar): relê e cancela a nova.
                if (doQa && entregas is not null && await entregas.QaPuladoNoBancoAsync(alvo.Fluxo.Id, ct))
                    await conclusao.PedirCancelamentoDaPipelineAsync(acao, pipeline.Value, ct);
            }
            finally
            {
                await ApagarTriggerTokenAsync(doGitLab, token.Value.Id, acao);
            }

            return await conclusao.ConfirmarAsync(acao, ct);
        }

        // rotular (E4b.4, critério 9): pós-produção, não é Etapa. Garante a tag `fluxo/<id>` (mesmo SHA; outro SHA = gitlab.tag-ja-existe), cria o
        // trigger token e dispara a pipeline `rotulo` sobre a tag. Confirmada = "pipeline criada". Retomada com PipelineId e Fluxo Superado/já rotulado
        // confirmam sem disparar. Falha aqui nunca mexe na Etapa prd (a Conclusão só marca a Etapa para disparar/promover/reexecutar).
        private async Task<ResultadoDaExecucao> ExecutarRotularAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            if (acao.PipelineId is not null)
                return await conclusao.ConfirmarAsync(acao, ct);

            var alvo = acao.FluxoId is { } fluxoId && entregas is not null
                ? await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct)
                : null;
            if (alvo?.Fluxo.Sha is not { } sha)
                return await conclusao.FalharAsync(acao, CodigoFluxoSemSha, ct);
            if (alvo.Fluxo.Versao is not { } versao)
                return await conclusao.FalharAsync(acao, CodigoFluxoSemVersao, ct);

            if (!alvo.Fluxo.Vivo || alvo.Fluxo.RotuladoEm is not null)
                return await conclusao.ConfirmarAsync(acao, ct);

            // A pipeline de produção já rotulou: a tag X.Y.Z no commit prova, e não há pipeline a criar. Sem a tag, a `rotulo` refaz.
            var rotulado = await gitlab.ObterShaDaTagAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, versao, ct);
            if (!rotulado.IsSuccess)
                return await TratarErroAsync(acao, rotulado.Errors[0], ct);
            if (string.Equals(rotulado.Value, sha, StringComparison.OrdinalIgnoreCase))
            {
                alvo.Fluxo.RegistrarRotuloAplicado((relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime);
                return await conclusao.ConfirmarAsync(acao, ct);
            }

            var tag = $"fluxo/{alvo.Fluxo.PublicId}";
            var criouTag = await gitlab.CriarTagAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, tag, sha, ct);
            if (!criouTag.IsSuccess)
                return await TratarErroAsync(acao, criouTag.Errors[0], ct);

            var token = await gitlab.CriarTriggerTokenAsync(
                doGitLab.Grupo, doGitLab.ProjetoGitLabId, $"{DescricaoDoToken}{acao.ChaveIdempotencia}", ct);
            if (!token.IsSuccess)
                return EhTransitorio(token.Errors[0])
                    ? ResultadoDaExecucao.Transitoria(token.Errors[0].Code)
                    : await conclusao.FalharAsync(acao, CodigoSemTriggerToken, ct);

            try
            {
                // Recheca no banco logo antes de criar a pipeline (o Superado pode ter sido gravado por outra transação durante a tag e o token).
                if (entregas is not null && await entregas.FluxoSuperadoNoBancoAsync(alvo.Fluxo.Id, ct))
                    return await conclusao.ConfirmarAsync(acao, ct);

                var variaveis = new Dictionary<string, string>
                {
                    ["PIPELINE_PROCESS"] = "rotulo",
                    ["PIPELINE_TITULO"] = Titulo("Rotular a versão", alvo.Fluxo, comVersao: true),
                    ["ARTEFATO_SHA"] = sha,
                    ["PIPELINE_VERSION"] = versao,
                    ["ENTREGA_ID"] = alvo.EntregaPublicId.ToString(),
                    ["FLUXO_ID"] = alvo.Fluxo.PublicId.ToString(),
                };
                var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                    doGitLab.Grupo, doGitLab.ProjetoGitLabId, token.Value.Token, tag, variaveis, ct);
                if (!pipeline.IsSuccess)
                    return await TratarErroAsync(acao, pipeline.Errors[0], ct);

                acao.RegistrarPipeline(pipeline.Value);
                await uow.SaveChangesAsync();
            }
            finally
            {
                await ApagarTriggerTokenAsync(doGitLab, token.Value.Id, acao);
            }

            return await conclusao.ConfirmarAsync(acao, ct);
        }

        // liberar e aplicar-flags (E7.3 critério 9 e E7.4): dispara a pipeline `liberacao` (ou `flag`, no Desligar e no Reaplicar) do Projeto sobre a tag `fluxo/<id>` (que o qa já criou), com ARTEFATO_SHA = SHA do Fluxo.
        // Diferente do `promover`, a Ação NÃO confirma ao criar a pipeline: segue `executando` com o PipelineId e quem a conclui é o fim da pipeline
        // (webhook, ControleDeFlags.AoFimDaPipelineAsync). Só então a Ação do Projeto dependente (DependeDeAcaoId) é pedida. Reentrega com PipelineId
        // não cria outra. Falha definitiva (sem SHA, token) falha a Ação; transitória é retry do consumer.
        private async Task<ResultadoDaExecucao> ExecutarLiberarAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            if (acao.PipelineId is not null)
                return ResultadoDaExecucao.AguardandoPipeline;

            var alvo = acao.FluxoId is { } fluxoId && entregas is not null
                ? await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct)
                : null;
            if (alvo?.Fluxo.Sha is not { } sha)
                return await conclusao.FalharAsync(acao, CodigoFluxoSemSha, ct);

            var token = await gitlab.CriarTriggerTokenAsync(
                doGitLab.Grupo, doGitLab.ProjetoGitLabId, $"{DescricaoDoToken}{acao.ChaveIdempotencia}", ct);
            if (!token.IsSuccess)
                return EhTransitorio(token.Errors[0])
                    ? ResultadoDaExecucao.Transitoria(token.Errors[0].Code)
                    : await conclusao.FalharAsync(acao, CodigoSemTriggerToken, ct);

            try
            {
                var variaveis = new Dictionary<string, string>
                {
                    ["PIPELINE_PROCESS"] = acao.Tipo is TipoAcaoBot.AplicarFlags ? "flag" : "liberacao",
                    ["PIPELINE_TITULO"] = acao.Tipo is TipoAcaoBot.AplicarFlags ? "Aplicar flags em produção" : "Liberar em produção",
                    ["PIPELINE_ENV"] = "production",
                    ["ENTREGA_ID"] = alvo.EntregaPublicId.ToString(),
                    ["FLUXO_ID"] = alvo.Fluxo.PublicId.ToString(),
                    ["ARTEFATO_SHA"] = sha,
                };
                var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                    doGitLab.Grupo, doGitLab.ProjetoGitLabId, token.Value.Token, $"fluxo/{alvo.Fluxo.PublicId}", variaveis, ct);
                if (!pipeline.IsSuccess)
                    return await TratarErroAsync(acao, pipeline.Errors[0], ct);

                acao.RegistrarPipeline(pipeline.Value);
                await uow.SaveChangesAsync();
            }
            finally
            {
                await ApagarTriggerTokenAsync(doGitLab, token.Value.Id, acao);
            }

            return ResultadoDaExecucao.AguardandoPipeline;
        }

        // E6.4: a Ação `reverter` dispara a pipeline `rollback` (production) sobre o SHA alvo, na tag do Fluxo revertido. Como a `liberar`, segue
        // `executando` com o PipelineId e quem a conclui é o fim da pipeline (webhook); reentrega com PipelineId não cria outra. Ao criar a pipeline
        // o RollbackDoProjeto vai de `pedido` a `executando` (mesma gravação do PipelineId). O motivo vai em Comentario, o SHA em ShaAlvo.
        private async Task<ResultadoDaExecucao> ExecutarReverterAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            if (acao.PipelineId is not null)
                return ResultadoDaExecucao.AguardandoPipeline;

            if (string.IsNullOrWhiteSpace(acao.ShaAlvo))
                return await conclusao.FalharAsync(acao, CodigoSemShaAlvo, ct);

            var alvo = acao.FluxoId is { } fluxoId && entregas is not null
                ? await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct)
                : null;
            if (alvo is null)
                return await conclusao.FalharAsync(acao, CodigoFluxoSemSha, ct);

            var token = await gitlab.CriarTriggerTokenAsync(
                doGitLab.Grupo, doGitLab.ProjetoGitLabId, $"{DescricaoDoToken}{acao.ChaveIdempotencia}", ct);
            if (!token.IsSuccess)
                return EhTransitorio(token.Errors[0])
                    ? ResultadoDaExecucao.Transitoria(token.Errors[0].Code)
                    : await conclusao.FalharAsync(acao, CodigoSemTriggerToken, ct);

            try
            {
                var variaveis = new Dictionary<string, string>
                {
                    ["PIPELINE_PROCESS"] = "rollback",
                    ["PIPELINE_TITULO"] = "Voltar a produção à versão anterior",
                    ["PIPELINE_ENV"] = "production",
                    ["ENTREGA_ID"] = alvo.EntregaPublicId.ToString(),
                    ["FLUXO_ID"] = alvo.Fluxo.PublicId.ToString(),
                    ["ROLLBACK_SHA"] = acao.ShaAlvo,
                    ["ROLLBACK_MOTIVO"] = acao.Comentario ?? string.Empty,
                };
                var pipeline = await gitlab.CriarPipelinePorTriggerAsync(
                    doGitLab.Grupo, doGitLab.ProjetoGitLabId, token.Value.Token, $"fluxo/{alvo.Fluxo.PublicId}", variaveis, ct);
                if (!pipeline.IsSuccess)
                    return await TratarErroAsync(acao, pipeline.Errors[0], ct);

                acao.RegistrarPipeline(pipeline.Value);
                if (rollbacks is not null
                    && await rollbacks.ObterAbertoDoProjetoAsync(acao.ProjetoId, ct) is { Estado: EstadoDoRollback.Pedido } rollback
                    && rollback.FluxoRevertidoId == acao.FluxoId)
                    _ = rollback.Iniciar(relogio.GetUtcNow().UtcDateTime);
                await uow.SaveChangesAsync();
            }
            finally
            {
                await ApagarTriggerTokenAsync(doGitLab, token.Value.Id, acao);
            }

            return ResultadoDaExecucao.AguardandoPipeline;
        }

        // Nome da pipeline no GitLab (`workflow:name` do template): o que ela faz, a versão quando já existe e as Fatias. O GitLab corta em 255.
        private static string Titulo(string oQue, FluxoEntity fluxo, bool comVersao)
        {
            var versao = comVersao && fluxo.Versao is { } v ? $" {v}" : string.Empty;
            var fatias = fluxo.Fatias.Count > 0 ? $" — {string.Join(", ", fluxo.Fatias.Select(f => f.CodigoFatia).Order(StringComparer.Ordinal))}" : string.Empty;
            var titulo = $"{oQue}{versao}{fatias}";
            return titulo.Length <= 200 ? titulo : titulo[..199] + "…";
        }

        private static bool EhPromocao(FluxoEntity fluxo, AmbienteDeploy ambiente) => ambiente switch
        {
            AmbienteDeploy.Hml => true,
            AmbienteDeploy.Producao => !(fluxo.Etapa(EtapaDoFluxo.Qa).Estado == EstadoEtapa.Pulada && fluxo.Etapa(EtapaDoFluxo.Hml).Estado == EstadoEtapa.Pulada),
            _ => false
        };

        // comentar-atalho (E4.5, critério 18): a MR da Fatia é achada pelo título `<Fatia> — ...` (a Esteira não grava o iid; a mergeada vence, depois
        // a mais nova) e recebe o comentário do Atalho, uma vez só (marcador de idempotência). Sem MR: falha definitiva; GitLab fora: retry do consumer.
        private async Task<ResultadoDaExecucao> ExecutarComentarAtalhoAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            var mrs = await gitlab.ListarMergeRequestsAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, ct);
            if (!mrs.IsSuccess)
                return await TratarErroAsync(acao, mrs.Errors[0], ct);

            var mr = mrs.Value.Where(m => DaFatia(m.Titulo, acao.FatiaCodigo))
                .OrderByDescending(m => string.Equals(m.Estado, "merged", StringComparison.OrdinalIgnoreCase)).ThenByDescending(m => m.Iid)
                .FirstOrDefault();
            if (mr is null)
                return await conclusao.FalharAsync(acao, CodigoMrDaFatiaNaoEncontrada, ct);

            var erro = await ComentarSeAusenteAsync(acao, doGitLab, mr.Iid, ct);
            return erro is null ? await conclusao.ConfirmarAsync(acao, ct) : await TratarErroAsync(acao, erro, ct);
        }

        private static bool DaFatia(string? titulo, string codigo)
        {
            var t = LeitorDeTitulo.Ler(titulo, [codigo]);
            return t is not null && t.NumeroTask is null && string.Equals(t.Codigo, codigo, StringComparison.OrdinalIgnoreCase);
        }

        // cancelar-pipeline (E4.4, critério 11; E4.7, critério 25): cancela a pipeline da Ação e a que a Etapa guarda (se for outra), sempre as
        // duas; só o Fluxo Superado ou cancelado apaga também a tag `fluxo/<id>`, mesmo com o cancelamento falhando (X6, critério 3). Os passos são
        // idempotentes, então a reentrega repete sem efeito. `gitlab.nao-cancelavel` (já terminal/apagada) é só Warning; erro transitório propaga ao
        // retry do consumer depois de tentar tudo; erro definitivo (ex.: sem permissão) falha a Ação só se não restou transitório.
        private async Task<ResultadoDaExecucao> ExecutarCancelarPipelineAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            var alvo = acao.FluxoId is { } fluxoId && entregas is not null
                ? await entregas.ObterFluxoParaDisparoAsync(fluxoId, ct)
                : null;
            if (alvo is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            // A pipeline da Ação (a que o pedido citou) e a que a Etapa guarda agora (o esteira-abrir pode ter registrado outra) são tratadas
            // simetricamente: tenta as duas sempre; erro definitivo (já terminal, não cancelável, 4xx) vira Warning; erro transitório
            // (5xx, timeout, 429) só propaga ao retry do consumer depois de tentar a outra, sem confirmar.
            var daEtapa = acao.Ambiente is { } amb
                ? alvo.Fluxo.Etapa(amb switch { AmbienteDeploy.Qa => EtapaDoFluxo.Qa, AmbienteDeploy.Hml => EtapaDoFluxo.Hml, _ => EtapaDoFluxo.Prd }).PipelineGitLabId
                : null;
            Erro? transitorio = null;
            Erro? definitivo = null;
            string? ondeDefinitivo = null;
            foreach (var pipelineId in new[] { acao.PipelineId, daEtapa }.OfType<long>().Distinct())
            {
                var cancelada = await gitlab.CancelarPipelineAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, pipelineId, ct);
                if (cancelada.IsSuccess)
                    continue;

                var erro = cancelada.Errors[0];
                if (erro.Code == CodigoNaoCancelavel)
                    log.LogWarning("Ação {Acao}: a pipeline {Pipeline} já terminal ({Codigo}); nada a cancelar.", acao.PublicId, pipelineId, erro.Code);
                else if (EhTransitorio(erro))
                    transitorio ??= erro;
                else if (definitivo is null)
                    (definitivo, ondeDefinitivo) = (erro, $"pipeline {pipelineId}");
            }

            // Só o Fluxo Superado ou cancelado (E6) perde a tag. O Atalho cancela a pipeline do qa de um Fluxo vivo e o revertido mantém a tag: a produção publica por ela e a pipeline `rollback` a usa como ref.
            if (!alvo.Fluxo.Vivo)
            {
                var apagou = await gitlab.ApagarTagAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, $"fluxo/{alvo.Fluxo.PublicId}", ct);
                if (!apagou.IsSuccess)
                {
                    var erro = apagou.Errors[0];
                    if (EhTransitorio(erro))
                        transitorio ??= erro;
                    else if (definitivo is null)
                        (definitivo, ondeDefinitivo) = (erro, "tag");
                }
            }

            // O transitório vence (o retry tenta tudo de novo e nenhuma pipeline fica rodando); o definitivo que ele esconde vai para o log.
            if (transitorio is not null)
            {
                if (definitivo is not null)
                    log.LogWarning("Ação {Acao}: erro definitivo em {Onde} ({Codigo}); o transitório vence e o retry repete.",
                        acao.PublicId, ondeDefinitivo, definitivo.Code);
                return await TratarErroAsync(acao, transitorio, ct);
            }
            if (definitivo is not null)
                return await TratarErroAsync(acao, definitivo, ct);

            return await conclusao.ConfirmarAsync(acao, ct);
        }

        private async Task<ResultadoDaExecucao> ExecutarAprovarAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            var mr = await gitlab.ObterMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, acao.MrIid, ct);
            if (!mr.IsSuccess)
                return await TratarErroAsync(acao, mr.Errors[0], ct);

            var estado = mr.Value.Estado;

            if (EstaAberta(estado))
            {
                // Critério 2: a pipeline da cabeça deixou de ser success depois do pedido -> falha sem mergear.
                if (!string.Equals(mr.Value.StatusPipeline, StatusVerde, StringComparison.OrdinalIgnoreCase))
                    return await conclusao.FalharAsync(acao, CodigoCiNaoVerde, ct);

                // Sem sha da cabeça não há como prender o merge: trata como CI não verde, sem mergear.
                if (string.IsNullOrEmpty(mr.Value.ShaCabeca))
                    return await conclusao.FalharAsync(acao, CodigoCiNaoVerde, ct);

                // Critério 1: merge commit, sem squash e sem apagar a branch de origem (a porta já manda assim).
                var merge = await gitlab.MergearMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, acao.MrIid, mr.Value.ShaCabeca, ct);
                if (!merge.IsSuccess)
                    return await TratarErroAsync(acao, merge.Errors[0], ct);
                if (!string.Equals(merge.Value.Estado, "merged", StringComparison.OrdinalIgnoreCase))
                    return await conclusao.FalharAsync(acao, CodigoMergeRecusado, ct);
            }
            else if (!string.Equals(estado, "merged", StringComparison.OrdinalIgnoreCase))
            {
                return await conclusao.FalharAsync(acao, CodigoMrNaoEstaAberta, ct);
            }

            // Comentário depois do merge e melhor-esforço: se falhar, não desfaz o merge nem falha a Ação (só log).
            var erroDoComentario = await ComentarSeAusenteAsync(acao, doGitLab, acao.MrIid, ct);
            if (erroDoComentario is not null)
                log.LogWarning("Ação {Acao}: comentário não postado depois do merge ({Codigo}); o merge já vale.",
                    acao.PublicId, erroDoComentario.Code);

            return await conclusao.ConfirmarAsync(acao, ct);
        }

        private async Task<ResultadoDaExecucao> ExecutarReprovarAsync(AcaoBotEntity acao, CancellationToken ct)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            var mr = await gitlab.ObterMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, acao.MrIid, ct);
            if (!mr.IsSuccess)
                return await TratarErroAsync(acao, mr.Errors[0], ct);

            var estado = mr.Value.Estado;
            var fechada = string.Equals(estado, "closed", StringComparison.OrdinalIgnoreCase);

            // merged ou locked: a MR não está aberta para reprovar.
            if (!EstaAberta(estado) && !fechada)
                return await conclusao.FalharAsync(acao, CodigoMrNaoEstaAberta, ct);

            // Critério 3: o comentário vem antes de fechar e é parte da Ação — se falhar, não fecha.
            var erroDoComentario = await ComentarSeAusenteAsync(acao, doGitLab, acao.MrIid, ct);
            if (erroDoComentario is not null)
                return await TratarErroAsync(acao, erroDoComentario, ct);

            // Já closed: idempotente, confirma sem repetir o fechamento (critério 10).
            if (fechada)
                return await conclusao.ConfirmarAsync(acao, ct);

            var resultadoFechar = await gitlab.FecharMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, acao.MrIid, ct);
            if (!resultadoFechar.IsSuccess)
                return await TratarErroAsync(acao, resultadoFechar.Errors[0], ct);
            if (!string.Equals(resultadoFechar.Value.Estado, "closed", StringComparison.OrdinalIgnoreCase))
                return await conclusao.FalharAsync(acao, CodigoMrNaoEstaAberta, ct);

            return await conclusao.ConfirmarAsync(acao, ct);
        }

        // reabrir (P2c, critérios 6, 7 e 16): reabre a MR closed e, só quando ela foi de fato reaberta, comenta com o nome
        // do humano neutralizado. O comentário é melhor-esforço: se falhar, só o código vai para o log e a Ação confirma.
        private Task<ResultadoDaExecucao> ExecutarReabrirAsync(AcaoBotEntity acao, CancellationToken ct)
            => ReabrirMergeRequestAsync(acao, ct, comentarDepoisDeReabrir: true);

        // Reabre a MR da Ação. Já aberta confirma sem chamar o GitLab; só closed é reaberta; merged falha.
        public async Task<ResultadoDaExecucao> ReabrirMergeRequestAsync(
            AcaoBotEntity acao, CancellationToken ct = default, bool comentarDepoisDeReabrir = false)
        {
            var doGitLab = await contexto.ResolverAsync(acao, ct);
            if (doGitLab is null)
                return await conclusao.FalharAsync(acao, CodigoProjetoNaoEncontrado, ct);

            var mr = await gitlab.ObterMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, acao.MrIid, ct);
            if (!mr.IsSuccess)
                return await TratarErroAsync(acao, mr.Errors[0], ct);

            if (EstaAberta(mr.Value.Estado))
                return await conclusao.ConfirmarAsync(acao, ct);

            if (!string.Equals(mr.Value.Estado, "closed", StringComparison.OrdinalIgnoreCase))
                return await conclusao.FalharAsync(acao, CodigoMrNaoEstaFechada, ct);

            var reaberta = await gitlab.ReabrirMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, acao.MrIid, ct);
            if (!reaberta.IsSuccess)
                return await TratarErroAsync(acao, reaberta.Errors[0], ct);
            if (!EstaAberta(reaberta.Value.Estado))
                return await conclusao.FalharAsync(acao, CodigoMrNaoEstaFechada, ct);

            if (comentarDepoisDeReabrir)
            {
                var erroDoComentario = await ComentarSeAusenteAsync(acao, doGitLab, acao.MrIid, ct);
                if (erroDoComentario is not null)
                    log.LogWarning("Ação {Acao}: comentário não postado depois de reabrir ({Codigo}); a reabertura já vale.",
                        acao.PublicId, erroDoComentario.Code);
            }

            return await conclusao.ConfirmarAsync(acao, ct);
        }

        // Procura o marcador da Ação nas notas; só comenta quando ele não existe. Devolve o erro (sem o texto do
        // comentário) quando a leitura ou a escrita falha, ou null quando o comentário está garantido (postado ou já presente).
        private async Task<Erro?> ComentarSeAusenteAsync(AcaoBotEntity acao, ContextoGitLab doGitLab, long mrIid, CancellationToken ct)
        {
            var marcador = $"<!-- esteira-acao:{acao.ChaveIdempotencia} -->";

            var notas = await gitlab.ListarNotasMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, mrIid, ct);
            if (!notas.IsSuccess)
            {
                // Sem ler as notas não dá para garantir que o comentário não seria duplicado.
                log.LogWarning("Ação {Acao}: não foi possível ler as notas da MR ({Codigo}).", acao.PublicId, notas.Errors[0].Code);
                return notas.Errors[0];
            }

            if (notas.Value.Any(nota => nota.Contains(marcador, StringComparison.Ordinal)))
                return null;

            var pessoa = await pessoas.ObterPorIdAsync(acao.PedidaPorPessoaId, ct);
            var corpo = CorpoDoComentario(acao, marcador, pessoa?.Nome);

            var comentario = await gitlab.ComentarMergeRequestAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, mrIid, corpo, ct);
            if (!comentario.IsSuccess)
            {
                log.LogWarning("Ação {Acao}: falha ao comentar na MR ({Codigo}).", acao.PublicId, comentario.Errors[0].Code);
                return comentario.Errors[0];
            }

            return null;
        }

        private static string CorpoDoComentario(AcaoBotEntity acao, string marcador, string? nomeDoHumano)
        {
            var nome = string.IsNullOrWhiteSpace(nomeDoHumano) ? "a Esteira" : nomeDoHumano;

            // O marcador abre o corpo (idempotência); no Reprovar o texto entra citado, linha a linha, para que uma
            // linha como `/merge` não vire ação rápida do GitLab executada como o bot. O nome também é neutralizado.
            return acao.Tipo switch
            {
                TipoAcaoBot.Reprovar => marcador + "\n" + CitacaoDoHumano.Citar(nome, acao.Comentario ?? string.Empty),
                TipoAcaoBot.Reabrir => marcador + "\n> Reaberta por " + CitacaoDoHumano.SemMencoes(SemQuebras(nome)) + ".",
                TipoAcaoBot.ComentarAtalho => marcador + "\n" + CitacaoDoHumano.CitarTexto(acao.Comentario ?? string.Empty),
                _ => marcador + "\n> Aprovado por " + CitacaoDoHumano.SemMencoes(SemQuebras(nome)) + "."
            };
        }

        private static string SemQuebras(string valor)
            => valor.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();

        // Critério 12: no começo de cada abrir-review apaga os trigger tokens `esteira-acao-*` mais velhos que uma hora.
        // Falha ao listar/apagar só vai para o log, sem o valor do token.
        private async Task LimparTriggerTokensAntigosAsync(ContextoGitLab doGitLab, AcaoBotEntity acao, CancellationToken ct)
        {
            try
            {
                var tokens = await gitlab.ListarTriggerTokensAsync(doGitLab.Grupo, doGitLab.ProjetoGitLabId, ct);
                if (!tokens.IsSuccess)
                {
                    log.LogWarning("Ação {Acao}: não foi possível listar os trigger tokens ({Codigo}).",
                        acao.PublicId, tokens.Errors[0].Code);
                    return;
                }

                var limite = relogio.GetUtcNow() - JanelaDeLimpeza;
                foreach (var token in tokens.Value.Where(t =>
                             t.Description.StartsWith(DescricaoDoToken, StringComparison.Ordinal) && t.CreatedAt < limite))
                    await ApagarTriggerTokenAsync(doGitLab, token.Id, acao);
            }
            catch (Exception ex)
            {
                log.LogWarning("Ação {Acao}: limpeza dos trigger tokens falhou ({Tipo}).", acao.PublicId, ex.GetType().Name);
            }
        }

        // Apaga o token sem deixar o cancelamento impedir a limpeza; qualquer falha só vai para o log (sem o valor).
        private async Task ApagarTriggerTokenAsync(ContextoGitLab doGitLab, long tokenId, AcaoBotEntity acao)
        {
            try
            {
                var apagado = await gitlab.ApagarTriggerTokenAsync(
                    doGitLab.Grupo, doGitLab.ProjetoGitLabId, tokenId, CancellationToken.None);
                if (!apagado.IsSuccess)
                    log.LogWarning("Ação {Acao}: trigger token não apagado ({Codigo}).", acao.PublicId, apagado.Errors[0].Code);
            }
            catch (Exception ex)
            {
                log.LogWarning("Ação {Acao}: falha ao apagar o trigger token ({Tipo}).", acao.PublicId, ex.GetType().Name);
            }
        }

        // Transitório (retry reentrega) x definitivo (a Ação já foi marcada falhou).
        private async Task<ResultadoDaExecucao> TratarErroAsync(AcaoBotEntity acao, Erro erro, CancellationToken ct)
            => EhTransitorio(erro)
                ? ResultadoDaExecucao.Transitoria(erro.Code)
                : await conclusao.FalharAsync(acao, erro.Code, ct);

        private static bool EhTransitorio(Erro erro)
            => erro.Code == CodigoIndisponivel || erro.Type == TipoErro.TooManyRequests;

        private static bool EstaAberta(string estado)
            => string.Equals(estado, "opened", StringComparison.OrdinalIgnoreCase);
    }
}
