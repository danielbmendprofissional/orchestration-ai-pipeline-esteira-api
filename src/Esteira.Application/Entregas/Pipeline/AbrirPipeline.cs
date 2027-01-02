using Esteira.Application.Common.Extensions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Esteira.Application.Entregas.Pipeline
{
    // Entrada do `esteira-abrir` já validada (passo 2): o que a E1.4 recebe. `Projeto` é o caminho já igualado ao
    // `project_path` do id_token e conferido como Projeto ativo cadastrado (passo 1).
    public sealed record AbrirPipelineEntrada(
        string Process,
        string Env,
        Guid EntregaId,
        Guid FluxoId,
        string Sha,
        string Projeto,
        string? PipelineId,
        string? Versao,
        string? AtalhoPor,
        string? AtalhoMotivo);

    public sealed record DestinoNaResposta(string Nome, int Ordem, IReadOnlyDictionary<string, string> Configuracao);

    public sealed record AbrirPipelineResposta(string FeatureFlags, IReadOnlyList<DestinoNaResposta> Destinos, decimal TetoCustoUsd, string Dast);

    // Passos 3–9 do `esteira-abrir` (processo suportado, Entrega e Fluxo, Ambiente, SHA, Atalho, ocupação, resposta).
    public interface IAbrirPipeline
    {
        Task<Result<AbrirPipelineResposta>> ExecutarAsync(AbrirPipelineEntrada entrada, CancellationToken cancellationToken = default);
    }

    // Porta de leitura: Id do Projeto ativo cadastrado com esse caminho do GitLab (nulo se não existe ou inativo).
    public interface IProjetoPorCaminhoQuery
    {
        Task<long?> ObterIdAtivoAsync(string caminho, CancellationToken cancellationToken = default);
    }

    // Porta de leitura: Destinos do Projeto no Ambiente, por Ordem, com a configuração cadastrada na A1.
    public interface IDestinosDaPipelineQuery
    {
        Task<IReadOnlyList<DestinoNaResposta>> ListarAsync(long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default);
    }

    // Porta de leitura (X3): teto de custo dos agentes definido na Aplicação (nulo = usa o padrão da Esteira).
    public interface ITetoCustoDaAplicacaoQuery
    {
        Task<decimal?> ObterAsync(long aplicacaoId, CancellationToken cancellationToken = default);
    }

    // Passos 3 a 9 do `esteira-abrir`, em ordem e fail-closed. Nunca consulta o GitLab.
    public sealed class AbrirPipelineHandler(
        IProjetoPorCaminhoQuery projetosPorCaminho,
        IEntregaRepositorio entregas,
        IProjetoRepositorio projetos,
        IOcupacaoAmbienteRepositorio ocupacoes,
        IDestinosDaPipelineQuery destinos,
        IUnitOfWork unitOfWork,
        TimeProvider relogio,
        ITetoCustoDaAplicacaoQuery tetoCusto,
        IOpcoesDosAgentes opcoesAgentes,
        IAcessoAplicacaoQuery? acesso = null,
        IPublicadorDeEventos? eventos = null,
        IOpcoesDaEntrega? opcoes = null,
        ILogger<AbrirPipelineHandler>? log = null,
        Esteira.Application.Entregas.Orquestracao.IOrquestradorDoFluxo? orquestrador = null,
        IDeployRepositorio? deploys = null,
        IOpcoesDaOrquestracao? opcoesDaOrquestracao = null,
        Esteira.Application.Entregas.Notas.IGeradorDeNotas? geradorDeNotas = null,
        ILiberacaoRepositorio? liberacoes = null,
        Esteira.Application.Interfaces.Fatias.IAcaoBotRepositorio? acoes = null,
        Esteira.Application.Entregas.Rollback.IRollbackRepositorio? rollbacks = null) : IAbrirPipeline
    {
        private static readonly Erro NaoSuportado = new("pipeline.processo-nao-suportado", "O processo não é suportado por esta versão da Esteira.", TipoErro.Failure);
        private static readonly Erro SemEntrega = new("pipeline.sem-entrega-aberta", "Não há Entrega aberta para este Fluxo.", TipoErro.Conflict);
        private static readonly Erro Desabilitado = new("ambiente.desabilitado", "O Ambiente não está habilitado no Projeto.", TipoErro.Failure);
        private static readonly Erro SemArtefato = new("pipeline.sem-artefato", "O Fluxo ainda não tem Artefato registrado.", TipoErro.Conflict);
        private static readonly Erro ShaDiferente = new("pipeline.sha-diferente", "O SHA difere do registrado no Fluxo.", TipoErro.Conflict);
        private static readonly Erro AtalhoObrigatorio = new("pipeline.atalho-obrigatorio", "O Atalho exige atalho_por e atalho_motivo.", TipoErro.Failure);
        private static readonly Erro EtapaAnteriorBloqueada = new("pipeline.etapa-anterior-bloqueada", "Uma Etapa anterior do Fluxo está bloqueada; corrija e reexecute antes de promover.", TipoErro.Conflict);
        private static readonly Erro FluxoSuperado = new("pipeline.fluxo-superado", "O Fluxo foi Superado por outro mais novo.", TipoErro.Conflict);
        private static readonly Erro FluxoCancelado = new("pipeline.fluxo-cancelado", "O Fluxo foi cancelado.", TipoErro.Conflict);
        private static readonly Erro EtapaPulada = new("pipeline.etapa-pulada", "A Etapa qa deste Fluxo foi pulada pelo Atalho; a pipeline do qa não deve rodar.", TipoErro.Conflict);
        private static readonly Erro SemVersao = new("pipeline.sem-versao", "O Fluxo ainda não tem versão.", TipoErro.Conflict);
        private static readonly Erro VersaoDiferente = new("pipeline.versao-diferente", "A versão difere da gravada no Fluxo.", TipoErro.Conflict);
        private static readonly Erro ProducaoNaoConcluida = new("pipeline.producao-nao-concluida", "A produção do Fluxo ainda não concluiu.", TipoErro.Conflict);
        private static readonly Erro SemAcaoDeFlag = new("pipeline.sem-acao-de-flag", "Não há Ação de liberação ou de flag em execução para este Fluxo.", TipoErro.Conflict);
        private static readonly Erro SemAcaoDeRollback = new("pipeline.sem-acao-de-rollback", "Não há Ação de rollback em execução para este Fluxo.", TipoErro.Conflict);
        private static readonly Erro ProjetoEmRollback = new("pipeline.projeto-em-rollback", "O Projeto está em rollback: espere o rollback terminar (ou reexecute, se falhou) antes de promover outro Fluxo.", TipoErro.Conflict);
        private const int TentativasDeReserva = 3;
        private static readonly Erro ConflitoDeGravacao = new("pipeline.conflito-de-gravacao", "Outra gravação concorrente no mesmo Fluxo; tente de novo.", TipoErro.Conflict);
        private static readonly Erro CorpoInvalido = new("pipeline.corpo-invalido", "O corpo da requisição é inválido.", TipoErro.Failure);

        public async Task<Result<AbrirPipelineResposta>> ExecutarAsync(AbrirPipelineEntrada entrada, CancellationToken cancellationToken = default)
        {
            // 3. Processo suportado.
            var promocao = entrada.Process == "promocao";
            var fluxoProcesso = entrada.Process == "fluxo";
            AmbienteDeploy ambiente;
            if (fluxoProcesso && entrada.Env == "qa") ambiente = AmbienteDeploy.Qa;
            else if (fluxoProcesso && entrada.Env == "production") ambiente = AmbienteDeploy.Producao;
            else if (promocao && entrada.Env == "hml") ambiente = AmbienteDeploy.Hml;
            else if (promocao && entrada.Env == "production") ambiente = AmbienteDeploy.Producao;
            // E4b.5: `rotulo` (pós-produção, sem ambiente) só com Features:E4b e env vazio.
            else if (entrada.Process == "rotulo" && string.IsNullOrEmpty(entrada.Env) && opcoesDaOrquestracao?.E4bLigada == true)
                return await AbrirRotuloAsync(entrada, cancellationToken);
            // E7.3: `liberacao` e `flag` (production) só com Features:E7; sem ela recusa como na E5.
            else if (entrada.Process is "liberacao" or "flag" && entrada.Env == "production" && opcoesDaOrquestracao?.E7Ligada == true)
                return await AbrirLiberacaoAsync(entrada, cancellationToken);
            // E6.4: `rollback` (production) do Fluxo revertido, com a Ação `reverter` executando. Só com Features:E6
            // (o feature_flags completo do banco é da E7); sem ela recusa como na E7.
            else if (entrada.Process == "rollback" && entrada.Env == "production" && opcoesDaOrquestracao?.E6Ligada == true)
                return await AbrirRollbackAsync(entrada, cancellationToken);
            else return NaoSuportado;

            // 4. Entrega aberta e Fluxo dela, do Projeto do token.
            var projetoId = await projetosPorCaminho.ObterIdAtivoAsync(entrada.Projeto, cancellationToken);
            var entrega = projetoId is null ? null : await entregas.ObterPorPublicIdAsync(entrada.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == entrada.FluxoId);
            if (entrega is null || fluxo is null || fluxo.ProjetoId != projetoId)
                return SemEntrega;
            // E4: Fluxo Superado (a Entrega pode já ter encerrado por isso) recusa com o motivo certo, antes de qualquer gravação.
            if (!fluxo.Vivo)
                return fluxo.Cancelado ? FluxoCancelado : FluxoSuperado;
            // E4 review r11 (fail-closed): o Atalho pulou o qa; a pipeline que ainda chegou aqui não registra Artefato, Deploy nem muda Etapa.
            if (orquestrador?.Ativo == true && fluxoProcesso && ambiente == AmbienteDeploy.Qa && fluxo.Etapa(EtapaDoFluxo.Qa).Estado == EstadoEtapa.Pulada)
                return EtapaPulada;
            // Idem para o deploy do hml que o Atalho pulou.
            if (orquestrador?.Ativo == true && promocao && ambiente == AmbienteDeploy.Hml && fluxo.Etapa(EtapaDoFluxo.Hml).Estado == EstadoEtapa.Pulada)
                return EtapaPulada;
            if (entrega.Situacao != SituacaoEntrega.Aberta)
                return SemEntrega;

            // 5. Ambiente habilitado.
            var cadastro = await projetos.ObterAmbienteAsync(fluxo.ProjetoId, ambiente, cancellationToken);
            if (cadastro is null || !cadastro.Habilitado)
                return Desabilitado;

            // E6.5 (critério 14): Projeto em rollback não promove Fluxo para a produção (`promocao` e `fluxo`, o Atalho não pula). E3c (critério 19): a Entrega de hotfix é a exceção.
            if (ambiente == AmbienteDeploy.Producao && entrega.Tipo != TipoEntrega.Hotfix && opcoesDaOrquestracao?.E6Ligada == true && rollbacks is not null
                && await rollbacks.ObterAbertoDoProjetoAsync(fluxo.ProjetoId, cancellationToken) is { Trava: true })
                return ProjetoEmRollback;

            // 6. SHA.
            if (promocao)
            {
                if (fluxo.Sha is null) return SemArtefato;
                if (fluxo.Sha != entrada.Sha) return ShaDiferente;
            }
            else
            {
                var registro = fluxo.RegistrarSha(entrada.Sha);
                if (!registro.IsSuccess) return Result<AbrirPipelineResposta>.Falha(registro.Errors.ToArray());
            }

            // E2: Etapa anterior bloqueada (gate/resultado) barra a promoção. O Atalho não passa por aqui (qa e hml ficam puladas).
            if (promocao && EtapasAnteriores(ambiente).Any(e => fluxo.Etapa(e).Estado == EstadoEtapa.Bloqueada))
                return EtapaAnteriorBloqueada;

            // 7. Atalho (só `fluxo` em production; a promocao nunca o honra).
            var etapasLigadas = opcoes?.E1bLigada == true;
            if (fluxoProcesso && ambiente == AmbienteDeploy.Producao)
            {
                if (string.IsNullOrWhiteSpace(entrada.AtalhoPor) || string.IsNullOrWhiteSpace(entrada.AtalhoMotivo))
                    return AtalhoObrigatorio;
                // E1b: o texto vira PuladaPor/PuladaMotivo (200/1000); acima disso recusa antes de gravar qualquer coisa.
                if (etapasLigadas && (entrada.AtalhoPor.Length > 200 || entrada.AtalhoMotivo.Length > 1000))
                    return CorpoInvalido;
            }

            // E1b: a Etapa muda na mesma gravação do SHA e da ocupação (nunca recusa a chamada: transição fora da tabela é no-op).
            // Pipeline que a Etapa do Ambiente tinha antes desta chamada: replay (mesmo id) não reinicia Deploy já terminado.
            var pipelineAnterior = fluxo.Etapa(ambiente switch { AmbienteDeploy.Qa => EtapaDoFluxo.Qa, AmbienteDeploy.Hml => EtapaDoFluxo.Hml, _ => EtapaDoFluxo.Prd }).PipelineGitLabId;
            var mudancas = etapasLigadas ? AplicarEtapas(fluxo, entrada, ambiente, relogio.GetUtcNow().UtcDateTime) : [];
            var gravou = true;

            // 8. Ocupação (hml e production). Grava na hora, junto com o SHA pendente.
            if (ambiente != AmbienteDeploy.Qa)
            {
                var quando = relogio.GetUtcNow().UtcDateTime;
                Result? reserva = null;
                // A gravação da reserva leva junto o Fluxo e a Etapa; outra chamada (ou o webhook) pode gravá-los antes.
                // Cada conflito solta as mudanças pendentes: relê a Etapa do vencedor, reaplica o fato desta chamada
                // (o pipeline_id não se perde) e reserva de novo; o evento sai depois do commit. Esgotadas as tentativas,
                // devolve conflito de domínio (409), nunca exceção.
                for (var tentativa = 1; reserva is null; tentativa++)
                {
                    try
                    {
                        reserva = await ocupacoes.ReservarAsync(fluxo.ProjetoId, ambiente, fluxo.Id, quando, cancellationToken);
                    }
                    catch (ConcorrenciaOtimistaException)
                    {
                        var gravado = await entregas.ObterShaGravadoDoFluxoAsync(fluxo.Id, cancellationToken);
                        if (gravado != entrada.Sha) return ShaDiferente;
                        if (tentativa >= TentativasDeReserva) return ConflitoDeGravacao;
                        foreach (var etapa in mudancas)
                            await entregas.RecarregarAsync(etapa, cancellationToken);
                        if (mudancas.Count > 0)
                            mudancas = AplicarEtapas(fluxo, entrada, ambiente, relogio.GetUtcNow().UtcDateTime);
                    }
                }
                if (!reserva.IsSuccess) return Result<AbrirPipelineResposta>.Falha(reserva.Errors.ToArray());
            }

            // E4 (critério 11): o Artefato do Fluxo novo no qa supera os mais velhos do Projeto, na mesma gravação.
            var e4 = orquestrador?.Ativo == true;
            var lista = await destinos.ListarAsync(fluxo.ProjetoId, ambiente, cancellationToken);
            // O orquestrador descarrega gravações parciais (liberação, fila) antes de reservar: elas só valem dentro de uma transação,
            // que desfaz tudo se algo falhar. Perder corrida (token/unicidade) devolve 409, nunca exceção.
            var emTransacao = e4 && fluxoProcesso && ambiente == AmbienteDeploy.Qa;
            var comitada = false;
            if (emTransacao)
                await unitOfWork.BeginTransactionAsync();
            try
            {
            if (emTransacao)
            {
                Result superou;
                try
                {
                    superou = await orquestrador!.AoSuperarAsync(new Esteira.Application.Entregas.Orquestracao.ContextoDaOrquestracao(entrega.AplicacaoId, entrega.AbertaPorPessoaId, Esteira.Domain.Aplicacoes.OrigemAuditoria.Pipeline), fluxo, cancellationToken);
                }
                catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
                {
                    return ConflitoDeGravacao;
                }

                if (!superou.IsSuccess)
                    return Result<AbrirPipelineResposta>.Falha(superou.Errors.ToArray());
            }

            // E4 (critério 17): uma linha de Deploy por Destino, na mesma gravação.
            if (e4 && deploys is not null)
                await RegistrarDeploysAsync(fluxo, ambiente, lista, pipelineAnterior, entrada.PipelineId, relogio.GetUtcNow().UtcDateTime, cancellationToken);

            // A promoção só mexe na Etapa (o SHA já estava gravado): se a reserva não gravou, grava agora.
            if (fluxoProcesso || (gravou && mudancas.Count > 0))
            {
                try
                {
                    await unitOfWork.SaveChangesAsync();
                }
                catch (ViolacaoDeUnicidadeException)
                {
                    // E4: outro Fluxo novo no qa pediu a mesma Ação (cancelar-pipeline do mesmo Fluxo mais velho) na mesma hora. Nada foi gravado:
                    // o esteira-abrir tenta de novo (agora vê o Superado e segue).
                    return ConflitoDeGravacao;
                }
                catch (ConcorrenciaOtimistaException)
                {
                    // Outra chamada gravou o Fluxo (ou a Etapa) entre a leitura e a gravação: vale o SHA que ela gravou.
                    gravou = false;
                    var gravado = await entregas.ObterShaGravadoDoFluxoAsync(fluxo.Id, cancellationToken);
                    // E4: ninguém gravou o SHA deste Fluxo: o conflito foi em outro Fluxo (o mais velho que esta chamada superava) e nada foi
                    // gravado. Não é SHA diferente: é gravação concorrente, o esteira-abrir tenta de novo.
                    if (fluxoProcesso && e4 && gravado is null) return ConflitoDeGravacao;
                    if (fluxoProcesso && gravado != entrada.Sha) return ShaDiferente;
                    log?.LogInformation("esteira-abrir: conflito ao gravar a Etapa; relê o vencedor e reaplica");
                    // E1b.3: o webhook pode ter gravado a Etapa primeiro. Relê o estado dele e reaplica o fato desta chamada
                    // (o pipeline_id novo não se perde); segundo conflito: o vencedor prevalece, sem erro.
                    if (mudancas.Count > 0)
                    {
                        foreach (var e in mudancas)
                            await entregas.RecarregarAsync(e, cancellationToken);
                        mudancas = AplicarEtapas(fluxo, entrada, ambiente, relogio.GetUtcNow().UtcDateTime);
                        try
                        {
                            await unitOfWork.SaveChangesAsync();
                            gravou = true;
                        }
                        catch (ViolacaoDeUnicidadeException)
                        {
                            return ConflitoDeGravacao;
                        }
                        catch (ConcorrenciaOtimistaException)
                        {
                            log?.LogInformation("esteira-abrir: segundo conflito na Etapa; o estado do vencedor prevalece");
                        }
                    }
                    // E4 (critério 19): no qa a gravação também leva o Superado dos Fluxos mais velhos. Se nada foi gravado, "o vencedor prevalece"
                    // esconderia um Superado perdido: devolve conflito e o esteira-abrir tenta de novo (agora com o estado do vencedor).
                    if (!gravou && e4 && fluxoProcesso && ambiente == AmbienteDeploy.Qa)
                        return ConflitoDeGravacao;
                }
            }

            if (emTransacao)
            {
                await unitOfWork.CommitAsync();
                comitada = true;
            }
            }
            finally
            {
                if (emTransacao && !comitada)
                    await unitOfWork.RollbackAsync();
            }

            if (gravou && mudancas.Count > 0)
                await PublicarAsync(entrega, fluxo, mudancas, cancellationToken);

            // E5: a Etapa começou e já está gravada. As Notas saem agora (no primeiro esteira-abrir do Fluxo, com ou sem HML), fora da
            // transação (leem o GitLab); falha de leitura não trava o Fluxo.
            if ((fluxoProcesso || promocao) && fluxo.NotasGeradasEm is null)
                await GerarNotasAsync(entrega, fluxo, cancellationToken);

            // 9. Resposta.
            var teto = await tetoCusto.ObterAsync(entrega.AplicacaoId, cancellationToken) ?? opcoesAgentes.TetoCustoPadraoUsd;
            // E7: com Features:E7 a produção devolve o estado completo do Projeto vindo do banco (um deploy novo não desliga Fatia já liberada).
            var featureFlags = ambiente == AmbienteDeploy.Producao && opcoesDaOrquestracao?.E7Ligada == true && liberacoes is not null
                ? fluxo.FeatureFlags(ambiente, await liberacoes.ListarFlagsDeProducaoAsync(fluxo.ProjetoId, cancellationToken))
                : fluxo.FeatureFlags(ambiente);
            return Result<AbrirPipelineResposta>.Sucesso(new AbrirPipelineResposta(featureFlags, lista, teto, await ScanAsync(fluxo.ProjetoId, cancellationToken)));
        }

        // Projeto sem registro (não deveria acontecer) fica no superficial: nunca desliga o scan sozinho.
        private async Task<string> ScanAsync(long projetoId, CancellationToken ct) =>
            EnumKebab.Texto((await projetos.ObterPorIdAsync(projetoId, ct))?.Scan ?? ScanDast.Superficial);

        private async Task GerarNotasAsync(EntregaEntity entrega, FluxoEntity fluxo, CancellationToken ct)
        {
            if (geradorDeNotas is null || opcoesDaOrquestracao?.E5Ligada != true)
                return;
            try
            {
                // ADR-0025: os repositórios da própria Esteira ficam fora do esquema.
                if ((await projetos.ObterPorIdAsync(fluxo.ProjetoId, ct))?.DaPropriaEsteira == true)
                    return;

                var gerada = await geradorDeNotas.GerarAsync(entrega.AplicacaoId, fluxo, ct);
                if (!gerada.IsSuccess)
                    log?.LogInformation("esteira-abrir: Notas do Fluxo {Fluxo} ficam pendentes ({Codigo})", fluxo.PublicId, gerada.Errors.FirstOrDefault()?.Code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning("esteira-abrir: geração das Notas falhou ({Tipo}); ficam pendentes", ex.GetType().Name);
            }
        }

        // E7.3: `liberacao` e `flag` conferem o Fluxo (Entrega, Superado, SHA, prd concluida) e a Ação correspondente `executando`, e respondem com o
        // feature_flags completo de produção; nunca gravam. Sem exigir a Entrega aberta: o desligar e o reaplicar rodam depois de ela concluir.
        private async Task<Result<AbrirPipelineResposta>> AbrirLiberacaoAsync(AbrirPipelineEntrada entrada, CancellationToken ct)
        {
            var projetoId = await projetosPorCaminho.ObterIdAtivoAsync(entrada.Projeto, ct);
            var entrega = projetoId is null ? null : await entregas.ObterPorPublicIdAsync(entrada.EntregaId, ct);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == entrada.FluxoId);
            if (entrega is null || fluxo is null || fluxo.ProjetoId != projetoId)
                return SemEntrega;
            if (!fluxo.Vivo)
                return fluxo.Cancelado ? FluxoCancelado : FluxoSuperado;
            if (fluxo.Sha is null)
                return SemArtefato;
            if (fluxo.Sha != entrada.Sha)
                return ShaDiferente;
            if (fluxo.Etapa(EtapaDoFluxo.Prd).Estado != EstadoEtapa.Concluido)
                return ProducaoNaoConcluida;

            var tipo = entrada.Process == "liberacao" ? Esteira.Domain.Fatias.TipoAcaoBot.Liberar
                : Esteira.Domain.Fatias.TipoAcaoBot.AplicarFlags;
            if (acoes is null || liberacoes is null || await acoes.ObterEmExecucaoDoFluxoAsync(fluxo.Id, tipo, ct) is null)
                return SemAcaoDeFlag;

            var lista = await destinos.ListarAsync(fluxo.ProjetoId, AmbienteDeploy.Producao, ct);
            var teto = await tetoCusto.ObterAsync(entrega.AplicacaoId, ct) ?? opcoesAgentes.TetoCustoPadraoUsd;
            var featureFlags = fluxo.FeatureFlags(AmbienteDeploy.Producao, await liberacoes.ListarFlagsDeProducaoAsync(fluxo.ProjetoId, ct));
            return Result<AbrirPipelineResposta>.Sucesso(new AbrirPipelineResposta(featureFlags, lista, teto, await ScanAsync(fluxo.ProjetoId, ct)));
        }

        // E6.4: o `rollback` confere o Fluxo revertido (Entrega e Projeto do token), a Ação `reverter` executando e o `sha` igual ao ShaAlvo dela (nunca
        // o SHA do próprio Fluxo: a pipeline publica o Artefato anterior), e responde com os Destinos de produção e o feature_flags completo do
        // Projeto vindo do banco; nunca grava. Não exige a Entrega aberta: o rollback roda depois de ela concluir.
        private async Task<Result<AbrirPipelineResposta>> AbrirRollbackAsync(AbrirPipelineEntrada entrada, CancellationToken ct)
        {
            var projetoId = await projetosPorCaminho.ObterIdAtivoAsync(entrada.Projeto, ct);
            var entrega = projetoId is null ? null : await entregas.ObterPorPublicIdAsync(entrada.EntregaId, ct);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == entrada.FluxoId);
            if (entrega is null || fluxo is null || fluxo.ProjetoId != projetoId)
                return SemEntrega;

            var acao = acoes is null ? null : await acoes.ObterEmExecucaoDoFluxoAsync(fluxo.Id, Esteira.Domain.Fatias.TipoAcaoBot.Reverter, ct);
            if (acao is null || liberacoes is null)
                return SemAcaoDeRollback;
            if (acao.ShaAlvo != entrada.Sha)
                return ShaDiferente;

            var lista = await destinos.ListarAsync(fluxo.ProjetoId, AmbienteDeploy.Producao, ct);
            var teto = await tetoCusto.ObterAsync(entrega.AplicacaoId, ct) ?? opcoesAgentes.TetoCustoPadraoUsd;
            var featureFlags = fluxo.FeatureFlags(AmbienteDeploy.Producao, await liberacoes.ListarFlagsDeProducaoAsync(fluxo.ProjetoId, ct));
            return Result<AbrirPipelineResposta>.Sucesso(new AbrirPipelineResposta(featureFlags, lista, teto, await ScanAsync(fluxo.ProjetoId, ct)));
        }

        // E4b.5: o `rotulo` só confere o Fluxo (Entrega, Superado, SHA, versão, prd concluida) e responde 200 mínimo; nunca grava.
        private async Task<Result<AbrirPipelineResposta>> AbrirRotuloAsync(AbrirPipelineEntrada entrada, CancellationToken ct)
        {
            var projetoId = await projetosPorCaminho.ObterIdAtivoAsync(entrada.Projeto, ct);
            var entrega = projetoId is null ? null : await entregas.ObterPorPublicIdAsync(entrada.EntregaId, ct);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == entrada.FluxoId);
            if (entrega is null || fluxo is null || fluxo.ProjetoId != projetoId)
                return SemEntrega;
            if (!fluxo.Vivo)
                return fluxo.Cancelado ? FluxoCancelado : FluxoSuperado;
            // E3c: o hotfix encerra junto com a produção, antes de o rótulo rodar.
            if (entrega.Situacao != SituacaoEntrega.Aberta && !(entrega.Tipo == TipoEntrega.Hotfix && entrega.Situacao == SituacaoEntrega.Encerrada))
                return SemEntrega;
            if (fluxo.Sha != entrada.Sha)
                return ShaDiferente;
            if (fluxo.Versao is null)
                return SemVersao;
            if (fluxo.Versao != entrada.Versao)
                return VersaoDiferente;
            if (fluxo.Etapa(EtapaDoFluxo.Prd).Estado != EstadoEtapa.Concluido)
                return ProducaoNaoConcluida;
            return Result<AbrirPipelineResposta>.Sucesso(new AbrirPipelineResposta(string.Empty, [], opcoesAgentes.TetoCustoPadraoUsd, EnumKebab.Texto(ScanDast.Desligado)));
        }

        // Cria a linha do Destino que ainda não existe; a que já terminou volta a executando (nova pipeline, retry/reexecução).
        private async Task RegistrarDeploysAsync(FluxoEntity fluxo, AmbienteDeploy ambiente, IReadOnlyList<DestinoNaResposta> lista, long? pipelineAnterior, string? pipelineDaChamada, DateTime em, CancellationToken ct)
        {
            var etapa = fluxo.Etapa(ambiente switch { AmbienteDeploy.Qa => EtapaDoFluxo.Qa, AmbienteDeploy.Hml => EtapaDoFluxo.Hml, _ => EtapaDoFluxo.Prd });
            foreach (var destino in lista)
            {
                var existente = await deploys!.ObterAsync(etapa.Id, destino.Nome, ct);
                if (existente is null)
                {
                    var novo = DeployEntity.Criar(etapa.Id, destino.Nome, destino.Ordem, em);
                    if (novo.IsSuccess)
                        await deploys.AdicionarAsync(novo.Value, ct);
                }
                else if (existente.Estado != EstadoDeploy.Executando && (long.TryParse(pipelineDaChamada, out var nova) ? nova : (long?)null) != pipelineAnterior)
                    existente.Reiniciar(null, em);
            }
        }

        private static EtapaDoFluxo[] EtapasAnteriores(AmbienteDeploy ambiente) => ambiente switch
        {
            AmbienteDeploy.Hml => [EtapaDoFluxo.Qa],
            AmbienteDeploy.Producao => [EtapaDoFluxo.Qa, EtapaDoFluxo.Hml],
            _ => []
        };

        // Tabela de fatos do `esteira-abrir` (spec E1b). Devolve só as Etapas que de fato mudaram.
        private List<EtapaFluxoEntity> AplicarEtapas(FluxoEntity fluxo, AbrirPipelineEntrada entrada, AmbienteDeploy ambiente, DateTime em)
        {
            var mudadas = new List<EtapaFluxoEntity>();
            long? pipelineId = long.TryParse(entrada.PipelineId, out var id) && id > 0 ? id : null;

            void Aplicar(EtapaDoFluxo etapa, Func<EtapaFluxoEntity, Result> transicao)
            {
                var e = fluxo.Etapa(etapa);
                var r = transicao(e);
                if (r.IsSuccess)
                    mudadas.Add(e);
                else
                    log?.LogInformation("esteira-abrir: transição da Etapa {Etapa} fora da tabela (no-op): {Codigo}", EnumKebab.Texto(etapa), r.Errors.FirstOrDefault()?.Code);
            }

            if (entrada.Process == "fluxo" && ambiente == AmbienteDeploy.Producao)
            {
                Aplicar(EtapaDoFluxo.Qa, e => PularSeNaoIniciada(e, entrada.AtalhoPor!, entrada.AtalhoMotivo!, em));
                Aplicar(EtapaDoFluxo.Hml, e => PularSeNaoIniciada(e, entrada.AtalhoPor!, entrada.AtalhoMotivo!, em));
                Aplicar(EtapaDoFluxo.Prd, e => e.IniciarExecucao(pipelineId, em));
            }
            else
            {
                var etapa = ambiente switch { AmbienteDeploy.Qa => EtapaDoFluxo.Qa, AmbienteDeploy.Hml => EtapaDoFluxo.Hml, _ => EtapaDoFluxo.Prd };
                Aplicar(etapa, e => e.IniciarExecucao(pipelineId, em));
            }
            return mudadas;
        }

        // O Atalho da pipeline (E1b) só pula Etapa em nao-iniciado; a ampliação do `Pular` (E3) é do Atalho da tela.
        private static Result PularSeNaoIniciada(EtapaFluxoEntity e, string por, string motivo, DateTime em) =>
            e.Estado == EstadoEtapa.NaoIniciado ? e.Pular(por, motivo, em) : Result.Falha(new Erro("etapa.transicao-invalida", "Etapa já saiu de nao-iniciado.", TipoErro.Conflict));

        // Depois do commit. Falha do tempo real nunca derruba o esteira-abrir (o front recarrega ao reconectar).
        private async Task PublicarAsync(EntregaEntity entrega, FluxoEntity fluxo, List<EtapaFluxoEntity> mudancas, CancellationToken ct)
        {
            if (eventos is null || acesso is null)
                return;
            try
            {
                var aplicacao = await acesso.ObterPublicIdAsync(entrega.AplicacaoId, ct);
                if (aplicacao is null)
                    return;
                foreach (var e in mudancas)
                    await eventos.PublicarAsync(new EntregaAtualizada(aplicacao.Value, entrega.PublicId, fluxo.PublicId, EnumKebab.Texto(e.Etapa), EnumKebab.Texto(e.Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "esteira-abrir: falha ao publicar entrega.atualizada");
            }
        }
    }
}
