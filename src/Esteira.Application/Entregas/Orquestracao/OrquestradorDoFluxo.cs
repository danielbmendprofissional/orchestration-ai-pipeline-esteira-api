using Esteira.Application.Common.Extensions;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MassTransit;

using Esteira.Application.Entregas.Queries;

namespace Esteira.Application.Entregas.Orquestracao
{
    // E4.3. Não conhece o EF: a violação de unicidade da reserva vira `ambiente.ocupado` no repositório e a perda da corrida da
    // Etapa (token) sobe como ConcorrenciaOtimistaException para quem decide (a transação dele desfaz tudo, inclusive as Ações).
    // `uow.SaveChangesAsync` aqui só descarrega liberação/saída da fila ANTES da reserva seguinte (o índice único não tolera os dois
    // no mesmo lote); continua dentro da transação aberta por quem chamou.
    public sealed class OrquestradorDoFluxo(
        IOpcoesDaOrquestracao opcoes, IOcupacaoAmbienteRepositorio ocupacoes, IFilaAmbienteRepositorio fila, IAcaoBotRepositorio acoes,
        IEntregaRepositorio entregas, IProjetoRepositorio projetos, IUnitOfWork uow, IAuditoria auditoria, IPublishEndpoint publicador,
        TimeProvider relogio, IConsultasDaOrquestracao? consultas = null,
        Esteira.Application.Entregas.Liberacao.IControleDeFlags? controleDeFlags = null,
        Esteira.Application.Entregas.Rollback.IRollbackDeProducao? rollbackDeProducao = null) : IOrquestradorDoFluxo
    {
        public bool Ativo => opcoes.E4Ligada;

        public async Task<Result> AoAprovarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, EtapaFluxoEntity etapa, CancellationToken cancellationToken = default)
        {
            if (etapa.Etapa != EtapaDoFluxo.Qa || etapa.Estado != EstadoEtapa.Concluido || await InertoAsync(fluxo, cancellationToken))
                return Result.Sucesso();

            // HML já pulado pelo Atalho: a produção passa direto para a vez do Publicador, sem reservar o hml.
            if (fluxo.Etapa(EtapaDoFluxo.Hml).Estado == EstadoEtapa.Pulada)
                return fluxo.AplicarAprovacao(relogio.GetUtcNow().UtcDateTime);

            // HML desligado no cadastro do Projeto: a Etapa é pulada e a produção passa direto para a vez do Publicador.
            if (await projetos.ObterAmbienteAsync(fluxo.ProjetoId, AmbienteDeploy.Hml, cancellationToken) is { Habilitado: false })
            {
                var agora = relogio.GetUtcNow().UtcDateTime;
                var pulada = fluxo.Etapa(EtapaDoFluxo.Hml).Pular("Esteira", EtapasNaLeitura.MotivoDoHmlDesligado, agora);
                if (!pulada.IsSuccess)
                    return pulada;

                Auditar(contexto, fluxo, AmbienteDeploy.Hml, "pulou (desligado no cadastro)");
                return fluxo.AplicarAprovacao(agora);
            }

            return await ReservarOuEnfileirarAsync(contexto, fluxo, AmbienteDeploy.Hml, cancellationToken);
        }

        public async Task<Result> AoConfirmarProducaoAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (await InertoAsync(fluxo, cancellationToken))
                return Result.Sucesso();

            return await ReservarOuEnfileirarAsync(contexto, fluxo, AmbienteDeploy.Producao, cancellationToken);
        }

        public async Task<Result> AoLiberarAsync(ContextoDaOrquestracao contexto, long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default)
        {
            if (ambiente == AmbienteDeploy.Qa || await ForaDoEsquemaAsync(projetoId, cancellationToken))
                return Result.Sucesso();

            var solta = await SoltarAsync(contexto, projetoId, ambiente, cancellationToken);
            // A condição é só da liberação pedida: não segue para a promoção (que pode soltar o hml do promovido).
            return solta.IsSuccess ? await PromoverProximoAsync(contexto with { SomenteDoFluxo = null }, projetoId, ambiente, cancellationToken) : solta;
        }

        private async Task<bool> ForaDoEsquemaAsync(long projetoId, CancellationToken ct)
            => !Ativo || await DaPropriaEsteiraAsync(projetoId, ct);

        private async Task<Result> SoltarAsync(ContextoDaOrquestracao contexto, long projetoId, AmbienteDeploy ambiente, CancellationToken cancellationToken)
        {
            var ocupante = await ocupacoes.ObterAsync(projetoId, ambiente, cancellationToken);
            // A condição vale sobre esta leitura, a que decide quem é solto: quem comitar depois dela esbarra no token de concorrência da linha.
            if (contexto.SomenteDoFluxo is { } esperado && ocupante?.FluxoId != esperado)
                return Result.Falha(OcupacaoAmbienteEntity.Ocupado());

            return ocupante is null ? Result.Sucesso() : await ocupacoes.LiberarAsync(projetoId, ambiente, ocupante.FluxoId, cancellationToken);
        }

        // E4b.4: a prd concluiu; Fluxo com número e ainda sem rótulo pede a Ação `rotular` (tentativa = TentativasDeRotulo), idempotente pela chave.
        // Roda na transação que libera a produção: se ela desfaz, a Ação some junto. Não muda Etapa, ocupação nem Entrega.
        public async Task<Result> AoConcluirProducaoAsync(ContextoDaOrquestracao contexto, long fluxoId, CancellationToken cancellationToken = default, bool exigirPedido = false)
        {
            var semPedido = exigirPedido ? Result.Falha(OrquestracaoErros.RotuloReaplicacaoInvalida) : Result.Sucesso();
            if (!Ativo)
                return semPedido;

            // E6.4: a prd concluiu; se o Projeto está em rollback concluido e este Fluxo é a correção (posterior ao revertido), a trava termina.
            // Mesma transação de quem concluiu. A versão deste Fluxo (AtribuirVersaoAsync) já saiu da maior publicada, inclusive a revertida.
            if (rollbackDeProducao is not null
                && (await entregas.ObterFluxoParaDisparoAsync(fluxoId, cancellationToken))?.Fluxo is { } concluido)
            {
                var encerrada = await rollbackDeProducao.AoConcluirCorrecaoAsync(contexto, concluido, cancellationToken);
                if (!encerrada.IsSuccess)
                    return encerrada;
            }

            // E3c: o hotfix (Fluxo PATCH) não tem Liberação: a produção concluída encerra a Entrega, na mesma gravação de quem concluiu.
            if ((await entregas.ObterFluxoParaDisparoAsync(fluxoId, cancellationToken)) is { Fluxo.TipoMudanca: TipoMudanca.Patch } hotfix)
                (await entregas.ObterPorPublicIdAsync(hotfix.EntregaPublicId, cancellationToken))?.EncerrarSeConcluida([]);

            // E7: a prd concluiu; cria a Liberação da Fatia quando este era o último Fluxo dela. Mesma transação de quem concluiu.
            if (opcoes.E7Ligada && controleDeFlags is not null)
            {
                var publicado = (await entregas.ObterFluxoParaDisparoAsync(fluxoId, cancellationToken))?.Fluxo;
                if (publicado is not null && !await DaPropriaEsteiraAsync(publicado.ProjetoId, cancellationToken))
                {
                    var criada = await controleDeFlags.AoPublicarFatiaAsync(publicado, cancellationToken);
                    if (!criada.IsSuccess)
                        return criada;
                }
            }

            if (!opcoes.E4bLigada)
                return semPedido;

            var alvo = await entregas.ObterFluxoParaDisparoAsync(fluxoId, cancellationToken);
            var fluxo = alvo?.Fluxo;
            if (fluxo is null || !fluxo.Vivo || fluxo.Versao is null || fluxo.RotuladoEm is not null
                || await DaPropriaEsteiraAsync(fluxo.ProjetoId, cancellationToken))
                return semPedido;

            var chave = AcaoBotEntity.MontarChaveDeFluxo(contexto.AplicacaoId, fluxo.Id, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, fluxo.TentativasDeRotulo);
            if (await acoes.ObterPorChaveAsync(chave, cancellationToken) is not null)
                return semPedido;

            var acao = AcaoBotEntity.CriarDeFluxo(
                contexto.AplicacaoId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, fluxo.TentativasDeRotulo,
                contexto.PessoaId, relogio.GetUtcNow().UtcDateTime);
            if (!acao.IsSuccess)
                return Result.Falha([.. acao.Errors]);

            await acoes.AdicionarAsync(acao.Value, cancellationToken);
            await publicador.Publish(
                new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.Rotular), string.Empty, acao.Value.ChaveIdempotencia), cancellationToken);
            return Result.Sucesso();
        }

        public async Task<Result> AoSairDoHmlAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (await InertoAsync(fluxo, cancellationToken) || !fluxo.DeveLiberarOcupacao(AmbienteDeploy.Hml, reservouProducao: false))
                return Result.Sucesso();

            var naFila = (await fila.ListarAsync(fluxo.ProjetoId, AmbienteDeploy.Hml, cancellationToken)).FirstOrDefault(f => f.FluxoId == fluxo.Id);
            if (naFila is not null)
            {
                fila.Remover(naFila);
                Auditar(contexto, fluxo, AmbienteDeploy.Hml, "saiu da fila");
            }

            return await SoltarSeAindaOcuparAsync(contexto, fluxo, AmbienteDeploy.Hml, cancellationToken);
        }

        public async Task<Result> AoPularQaEmExecucaoAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (await InertoAsync(fluxo, cancellationToken))
                return Result.Sucesso();

            // A pipeline do qa pode já existir sem a Etapa saber (esteira-abrir ainda não chegou): vem da Ação do qa da tentativa atual
            // (disparar-fluxo na 0, reexecutar depois), que vale mais que a pipeline velha que a Etapa ainda guarda; sem ela, a da Etapa.
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            var tipo = qa.TentativasDeDisparo > 0 ? TipoAcaoBot.Reexecutar : TipoAcaoBot.DispararFluxo;
            var daAcao = await acoes.ObterPorChaveAsync(
                AcaoBotEntity.MontarChaveDeFluxo(contexto.AplicacaoId, fluxo.Id, tipo, AmbienteDeploy.Qa, qa.TentativasDeDisparo), cancellationToken);
            var pipelineId = daAcao?.PipelineId ?? qa.PipelineGitLabId;
            if (pipelineId is null)
                return Result.Sucesso();

            var agora = relogio.GetUtcNow().UtcDateTime;
            var pedido = await PedirCancelamentoAsync(contexto, contexto.AplicacaoId, fluxo, AmbienteDeploy.Qa, EtapaDoFluxo.Qa, agora, cancellationToken, pipelineId);
            if (pedido.IsSuccess)
                Auditar(contexto, fluxo, AmbienteDeploy.Qa, "cancelou a pipeline do qa (Atalho)");
            return pedido;
        }

        public async Task<Result> AoPularHmlEmExecucaoAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (await InertoAsync(fluxo, cancellationToken) || fluxo.Etapa(EtapaDoFluxo.Hml).PipelineGitLabId is not { } pipelineId)
                return Result.Sucesso();

            var pedido = await PedirCancelamentoAsync(
                contexto, contexto.AplicacaoId, fluxo, AmbienteDeploy.Hml, EtapaDoFluxo.Hml, relogio.GetUtcNow().UtcDateTime, cancellationToken, pipelineId);
            if (pedido.IsSuccess)
                Auditar(contexto, fluxo, AmbienteDeploy.Hml, "cancelou a pipeline do hml (Atalho)");
            return pedido;
        }

        // Duas fases: primeiro todos os elegíveis viram Superados (e pedem `cancelar-pipeline`), depois soltam ocupação e fila. Assim a
        // liberação de um nunca promove outro que também está sendo Superado agora.
        public async Task<Result> AoSuperarAsync(ContextoDaOrquestracao contexto, FluxoEntity novoFluxo, CancellationToken cancellationToken = default)
        {
            if (!Ativo || consultas is null || !novoFluxo.Vivo || await DaPropriaEsteiraAsync(novoFluxo.ProjetoId, cancellationToken))
                return Result.Sucesso();

            var agora = relogio.GetUtcNow().UtcDateTime;
            var superados = new List<(EntregaEntity Entrega, FluxoEntity Fluxo)>();
            var abertas = await consultas.ListarEntregasAbertasComFluxosAnterioresAsync(novoFluxo.ProjetoId, novoFluxo.Id, cancellationToken);
            foreach (var entrega in abertas)
            {
                foreach (var fluxo in entrega.Fluxos.Where(f => f.ElegivelParaSuperarNoQa(novoFluxo)))
                {
                    var superado = fluxo.Superar(novoFluxo.Id, agora);
                    if (!superado.IsSuccess)
                        return superado;

                    var pedido = await PedirCancelamentoAsync(contexto, entrega.AplicacaoId, fluxo, AmbienteDeploy.Qa, EtapaDoFluxo.Qa, agora, cancellationToken);
                    if (!pedido.IsSuccess)
                        return pedido;

                    Auditar(contexto, fluxo, AmbienteDeploy.Qa, $"foi Superado pelo Fluxo {novoFluxo.PublicId}");
                    superados.Add((entrega, fluxo));
                    // O encerramento decide sobre o estado lido aqui: sem tocar a Entrega, duas chamadas que superam Fluxos diferentes
                    // dela não conflitam e nenhuma a encerra. A perdedora sobe ConcorrenciaOtimista e o chamador tenta de novo.
                    entregas.Tocar(entrega);
                }
            }

            foreach (var (entrega, fluxo) in superados)
            {
                foreach (var ambiente in new[] { AmbienteDeploy.Hml, AmbienteDeploy.Producao })
                {
                    var naFila = (await fila.ListarAsync(fluxo.ProjetoId, ambiente, cancellationToken)).FirstOrDefault(f => f.FluxoId == fluxo.Id);
                    if (naFila is not null)
                    {
                        fila.Remover(naFila);
                        Auditar(contexto, fluxo, ambiente, "saiu da fila");
                    }

                    var liberada = await SoltarSeAindaOcuparAsync(contexto, fluxo, ambiente, cancellationToken);
                    if (!liberada.IsSuccess)
                        return liberada;
                }

                entrega.EncerrarSeSuperada();
            }

            return Result.Sucesso();
        }

        // E6.2: Ação `cancelar-pipeline` (chave com a tentativa 1, para não colidir com a do Atalho/Superado, que usam a 0) para a pipeline da
        // Etapa em execução (a mais adiantada; sem nenhuma, só a tag), depois tira o Fluxo das filas e solta o que ele ocupa, promovendo a fila.
        public async Task<Result> AoCancelarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (!Ativo || await DaPropriaEsteiraAsync(fluxo.ProjetoId, cancellationToken))
                return Result.Sucesso();

            var agora = relogio.GetUtcNow().UtcDateTime;
            var emCurso = new[] { EtapaDoFluxo.Prd, EtapaDoFluxo.Hml, EtapaDoFluxo.Qa }
                .Select(fluxo.Etapa).FirstOrDefault(e => e.Estado == EstadoEtapa.Executando && e.PipelineGitLabId is not null)
                ?? fluxo.Etapa(EtapaDoFluxo.Qa);
            var ambienteDaAcao = emCurso.Etapa switch { EtapaDoFluxo.Hml => AmbienteDeploy.Hml, EtapaDoFluxo.Prd => AmbienteDeploy.Producao, _ => AmbienteDeploy.Qa };
            var pedido = await PedirCancelamentoAsync(contexto, contexto.AplicacaoId, fluxo, ambienteDaAcao, emCurso.Etapa, agora, cancellationToken, tentativa: 1);
            if (!pedido.IsSuccess)
                return pedido;

            Auditar(contexto, fluxo, ambienteDaAcao, "cancelou a pipeline (Cancelamento)");
            foreach (var ambiente in new[] { AmbienteDeploy.Hml, AmbienteDeploy.Producao })
            {
                var naFila = (await fila.ListarAsync(fluxo.ProjetoId, ambiente, cancellationToken)).FirstOrDefault(f => f.FluxoId == fluxo.Id);
                if (naFila is not null)
                {
                    fila.Remover(naFila);
                    Auditar(contexto, fluxo, ambiente, "saiu da fila");
                }

                var liberada = await SoltarSeAindaOcuparAsync(contexto, fluxo, ambiente, cancellationToken);
                if (!liberada.IsSuccess)
                    return liberada;
            }

            return Result.Sucesso();
        }

        // X8: solta só se o Fluxo ainda ocupa. A soltura relê o ocupante, e uma liberação concorrente entre as duas leituras
        // já pôs outro no lugar: aí não há o que soltar e a operação de quem chamou segue. Falha da promoção do próximo
        // (mesmo `ambiente.ocupado`) sobe, para quem chamou desfazer a transação.
        private async Task<Result> SoltarSeAindaOcuparAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, AmbienteDeploy ambiente, CancellationToken cancellationToken)
        {
            var ocupante = await ocupacoes.ObterAsync(fluxo.ProjetoId, ambiente, cancellationToken);
            if (ocupante?.FluxoId != fluxo.Id || await ForaDoEsquemaAsync(fluxo.ProjetoId, cancellationToken))
                return Result.Sucesso();

            var solta = await SoltarAsync(contexto with { SomenteDoFluxo = fluxo.Id }, fluxo.ProjetoId, ambiente, cancellationToken);
            if (!solta.IsSuccess)
                return solta.Errors[0].Code == OcupacaoAmbienteEntity.Ocupado().Code ? Result.Sucesso() : solta;

            return await PromoverProximoAsync(contexto, fluxo.ProjetoId, ambiente, cancellationToken);
        }

        public async Task<Result> SubstituirAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, CancellationToken cancellationToken = default)
        {
            if (await InertoAsync(fluxo, cancellationToken))
                return Result.Falha(OrquestracaoErros.NaoEstaNaFila);

            var entrada = (await fila.ListarAsync(fluxo.ProjetoId, AmbienteDeploy.Hml, cancellationToken)).FirstOrDefault(f => f.FluxoId == fluxo.Id);
            if (entrada is null)
                return Result.Falha(OrquestracaoErros.NaoEstaNaFila);

            var ocupante = await ocupacoes.ObterAsync(fluxo.ProjetoId, AmbienteDeploy.Hml, cancellationToken);
            if (ocupante is not null && ocupante.FluxoId != fluxo.Id)
            {
                var alvo = await entregas.ObterFluxoParaDisparoAsync(ocupante.FluxoId, cancellationToken);
                if (alvo is not null)
                {
                    var superado = alvo.Fluxo.Superar(fluxo.Id, relogio.GetUtcNow().UtcDateTime);
                    if (!superado.IsSuccess)
                        return superado;
                    // Como no Superado do qa: Ação cancelar-pipeline (pipeline do hml; o executor apaga a tag) e Entrega encerrada se todos Superados.
                    var pedido = await PedirCancelamentoAsync(
                        contexto, contexto.AplicacaoId, alvo.Fluxo, AmbienteDeploy.Hml, EtapaDoFluxo.Hml, relogio.GetUtcNow().UtcDateTime, cancellationToken);
                    if (!pedido.IsSuccess)
                        return pedido;

                    Auditar(contexto, alvo.Fluxo, AmbienteDeploy.Hml, $"foi Superado ao Substituir pelo Fluxo {fluxo.PublicId}");
                    // O ocupante do hml pode já esperar a produção: Superado não pode ser promovido depois.
                    var naFilaDaProducao = (await fila.ListarAsync(alvo.Fluxo.ProjetoId, AmbienteDeploy.Producao, cancellationToken)).FirstOrDefault(f => f.FluxoId == alvo.Fluxo.Id);
                    if (naFilaDaProducao is not null)
                    {
                        fila.Remover(naFilaDaProducao);
                        Auditar(contexto, alvo.Fluxo, AmbienteDeploy.Producao, "saiu da fila");
                    }

                    var entregaDoAlvo = await entregas.ObterPorPublicIdAsync(alvo.EntregaPublicId, cancellationToken);
                    if (entregaDoAlvo is not null)
                    {
                        entregas.Tocar(entregaDoAlvo);
                        entregaDoAlvo.EncerrarSeSuperada();
                    }
                }

                var liberada = await ocupacoes.LiberarAsync(fluxo.ProjetoId, AmbienteDeploy.Hml, ocupante.FluxoId, cancellationToken);
                if (!liberada.IsSuccess)
                    return liberada;
            }

            fila.Remover(entrada);
            Auditar(contexto, fluxo, AmbienteDeploy.Hml, "saiu da fila ao Substituir");
            await uow.SaveChangesAsync();

            return await ReservarEPedirAsync(contexto, fluxo, AmbienteDeploy.Hml, cancellationToken);
        }

        // Ação `cancelar-pipeline` do Fluxo Superado: leva o PipelineGitLabId da Etapa (se houver); o executor também apaga a tag `fluxo/<id>` quando o Fluxo é Superado (no Atalho a tag fica: a produção publica por ela).
        private async Task<Result> PedirCancelamentoAsync(
            ContextoDaOrquestracao contexto, long aplicacaoId, FluxoEntity fluxo, AmbienteDeploy ambiente, EtapaDoFluxo etapa, DateTime agora, CancellationToken ct, long? pipelineDaAcao = null, int tentativa = 0)
        {
            var acao = AcaoBotEntity.CriarDeFluxo(aplicacaoId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.CancelarPipeline, ambiente, tentativa, contexto.PessoaId, agora);
            if (!acao.IsSuccess)
                return Result.Falha([.. acao.Errors]);
            if ((pipelineDaAcao ?? fluxo.Etapa(etapa).PipelineGitLabId) is { } pipelineId)
                acao.Value.RegistrarPipeline(pipelineId);

            await acoes.AdicionarAsync(acao.Value, ct);
            await publicador.Publish(
                new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.CancelarPipeline), string.Empty, acao.Value.ChaveIdempotencia), ct);
            return Result.Sucesso();
        }

        // E4.5: a ocupação do Ambiente não é tocada (falhou mantém). A Ação nova leva a tentativa na chave e o `esteira-abrir` da nova
        // pipeline é quem leva a Etapa a `executando`.
        public async Task<Result> ReexecutarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, EtapaFluxoEntity etapa, CancellationToken cancellationToken = default, bool reconstruir = false)
        {
            var tentativaAtual = RegrasDaReexecucao.ChaveDaTentativaAtual(contexto.AplicacaoId, fluxo, etapa) is { } chave
                ? await acoes.ObterPorChaveAsync(chave, cancellationToken)
                : null;
            var prazo = TimeSpan.FromMinutes(opcoes.PrazoDaReexecucaoMinutos > 0 ? opcoes.PrazoDaReexecucaoMinutos : 15);
            if (!Ativo || RegrasDaReexecucao.Recusa(fluxo, etapa, await DaPropriaEsteiraAsync(fluxo.ProjetoId, cancellationToken), tentativaAtual,
                    relogio.GetUtcNow().UtcDateTime, prazo))
                return Result.Falha(OrquestracaoErros.ReexecucaoInvalida);

            var agora = relogio.GetUtcNow().UtcDateTime;
            var reexecutada = etapa.Reexecutar(agora);
            if (!reexecutada.IsSuccess)
                return reexecutada;

            var ambiente = etapa.Etapa switch
            {
                EtapaDoFluxo.Qa => AmbienteDeploy.Qa,
                EtapaDoFluxo.Hml => AmbienteDeploy.Hml,
                _ => AmbienteDeploy.Producao
            };
            // E4.8: reaproveita a imagem (processo `promocao`) só com evidência de que ela existe: o qa do Fluxo chegou ao deploy
            // (aguardando-aprovacao/concluido) ou tem Deploy concluído. O Sha não prova (nasce na abertura, antes de qualquer build).
            // No qa o `fluxo` roda sempre (com os scans). `reconstruir` força o `fluxo` nos outros Ambientes.
            // Nenhum dos dois constrói a imagem de novo: o template reaproveita a do mesmo SHA.
            var reaproveita = !reconstruir && (ambiente != AmbienteDeploy.Qa || opcoes.ReaproveitarArtefatoNoQa)
                && await TemImagemAsync(fluxo, cancellationToken);
            var acao = AcaoBotEntity.CriarDeFluxo(
                contexto.AplicacaoId, fluxo.ProjetoId, fluxo.Id, TipoAcaoBot.Reexecutar, ambiente, etapa.TentativasDeDisparo, contexto.PessoaId, agora,
                reaproveita ? AcaoBotEntity.ReaproveitarImagem : AcaoBotEntity.ReconstruirImagem);
            if (!acao.IsSuccess)
                return Result.Falha([.. acao.Errors]);

            await acoes.AdicionarAsync(acao.Value, cancellationToken);
            await publicador.Publish(
                new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(TipoAcaoBot.Reexecutar), string.Empty, acao.Value.ChaveIdempotencia), cancellationToken);
            Auditar(contexto, fluxo, ambiente,
                $"reexecutou (tentativa {etapa.TentativasDeDisparo}), {(reaproveita ? "só publicando de novo" : "rodando o fluxo inteiro de novo")}");
            return Result.Sucesso();
        }

        private async Task<bool> TemImagemAsync(FluxoEntity fluxo, CancellationToken ct)
        {
            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            return qa.Estado is EstadoEtapa.AguardandoAprovacao or EstadoEtapa.Concluido
                || (consultas is not null && await consultas.TemDeployConcluidoAsync(qa.Id, ct));
        }

        private async Task<Result> ReservarOuEnfileirarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, AmbienteDeploy ambiente, CancellationToken ct)
        {
            // `ambiente.ocupado` sem ocupante: o vencedor da corrida já liberou entre a violação e a leitura; refaz a reserva (nunca enfileira
            // com o Ambiente livre). Limitado para não girar se a reserva insistir em recusar.
            OcupacaoAmbienteEntity? atual = null;
            for (var tentativa = 0; tentativa < 3; tentativa++)
            {
                var reserva = await ReservarEPedirAsync(contexto, fluxo, ambiente, ct);
                if (reserva.IsSuccess || reserva.Errors[0].Code != OcupacaoAmbienteEntity.Ocupado().Code)
                    return reserva;

                atual = await ocupacoes.ObterAsync(fluxo.ProjetoId, ambiente, ct);
                if (atual is not null)
                    break;
            }

            if (atual is null)
                return Result.Falha(OcupacaoAmbienteEntity.Ocupado());

            var naFila = await fila.ListarAsync(fluxo.ProjetoId, ambiente, ct);
            var entrada = FilaAmbienteEntity.Entrar(atual, naFila, fluxo.ProjetoId, ambiente, fluxo.Id, relogio.GetUtcNow().UtcDateTime);
            if (!entrada.IsSuccess)
                return Result.Falha([.. entrada.Errors]);

            if (entrada.Value is { } nova && !naFila.Contains(nova))
            {
                await fila.AdicionarAsync(nova, ct);
                Auditar(contexto, fluxo, ambiente, "entrou na fila");
            }

            return Result.Sucesso();
        }

        // Reserva o Ambiente e grava a Ação (outbox). Ao reservar a produção, o hml do Fluxo sai junto e a fila dele anda.
        private async Task<Result> ReservarEPedirAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, AmbienteDeploy ambiente, CancellationToken ct)
        {
            var reserva = await ocupacoes.ReservarAsync(fluxo.ProjetoId, ambiente, fluxo.Id, relogio.GetUtcNow().UtcDateTime, ct);
            if (!reserva.IsSuccess)
                return reserva;

            if (ambiente == AmbienteDeploy.Producao)
            {
                var versionado = await AtribuirVersaoAsync(fluxo, ct);
                if (!versionado.IsSuccess)
                    return versionado;

                var liberada = await ocupacoes.LiberarAsync(fluxo.ProjetoId, AmbienteDeploy.Hml, fluxo.Id, ct);
                // Só quem ocupa solta; o hml livre (ou de outro Fluxo) não é problema da produção.
                if (liberada.IsSuccess)
                {
                    var proximo = await PromoverProximoAsync(contexto, fluxo.ProjetoId, AmbienteDeploy.Hml, ct);
                    if (!proximo.IsSuccess)
                        return proximo;
                }
            }

            var atalho = ambiente == AmbienteDeploy.Producao
                && fluxo.Etapa(EtapaDoFluxo.Qa).Estado == EstadoEtapa.Pulada && fluxo.Etapa(EtapaDoFluxo.Hml).Estado == EstadoEtapa.Pulada;
            var tipo = atalho ? TipoAcaoBot.DispararFluxo : TipoAcaoBot.Promover;
            var etapa = fluxo.Etapa(ambiente == AmbienteDeploy.Hml ? EtapaDoFluxo.Hml : EtapaDoFluxo.Prd);

            var acao = AcaoBotEntity.CriarDeFluxo(
                contexto.AplicacaoId, fluxo.ProjetoId, fluxo.Id, tipo, ambiente, etapa.TentativasDeDisparo, contexto.PessoaId, relogio.GetUtcNow().UtcDateTime);
            if (!acao.IsSuccess)
                return Result.Falha([.. acao.Errors]);

            await acoes.AdicionarAsync(acao.Value, ct);
            await publicador.Publish(
                new AcaoBotPedida(acao.Value.PublicId, EnumKebab.Texto(tipo), string.Empty, acao.Value.ChaveIdempotencia), ct);
            Auditar(contexto, fluxo, ambiente, atalho ? "disparou o Fluxo (Atalho)" : "promoveu");
            return Result.Sucesso();
        }

        // E4b.2: o número X.Y.Z nasce junto com a reserva da produção (confirmar com a produção livre, Atalho e promoção da fila passam por
        // ReservarEPedirAsync), sobre as versões gravadas neste instante. Sem Features:E4b, ou com número já gravado, não faz nada. O índice único
        // (ProjetoId, Versao) é a defesa final: a perdedora da corrida sobe ViolacaoDeUnicidade no commit de quem decide.
        private async Task<Result> AtribuirVersaoAsync(FluxoEntity fluxo, CancellationToken ct)
        {
            if (!opcoes.E4bLigada || fluxo.Versao is not null || !fluxo.Vivo || await DaPropriaEsteiraAsync(fluxo.ProjetoId, ct))
                return Result.Sucesso();

            VersaoPublicada? maior = null;
            foreach (var texto in await entregas.ListarVersoesDoProjetoAsync(fluxo.ProjetoId, ct))
            {
                var lida = VersaoPublicada.Criar(texto);
                if (lida.IsSuccess && lida.Value.CompareTo(maior) > 0)
                    maior = lida.Value;
            }

            return fluxo.AtribuirVersao(VersaoPublicada.Proxima(fluxo.TipoMudanca, maior));
        }

        // O primeiro da fila (FIFO) que ainda vale entra: sai da fila, reserva e Ação, na mesma transação. Superado, cancelado e revertido são descartados.
        private async Task<Result> PromoverProximoAsync(ContextoDaOrquestracao contexto, long projetoId, AmbienteDeploy ambiente, CancellationToken ct)
        {
            foreach (var entrada in await fila.ListarAsync(projetoId, ambiente, ct))
            {
                fila.Remover(entrada);
                var alvo = await entregas.ObterFluxoParaDisparoAsync(entrada.FluxoId, ct);
                if (alvo is null || !alvo.Fluxo.Operavel)
                    continue;

                // Descarrega a liberação e a saída da fila antes da reserva seguinte (mesma transação).
                await uow.SaveChangesAsync();
                Auditar(contexto, alvo.Fluxo, ambiente, "saiu da fila");
                return await ReservarEPedirAsync(contexto, alvo.Fluxo, ambiente, ct);
            }

            return Result.Sucesso();
        }

        private async Task<bool> InertoAsync(FluxoEntity fluxo, CancellationToken ct)
            => !Ativo || !fluxo.Operavel || await DaPropriaEsteiraAsync(fluxo.ProjetoId, ct);

        // ADR-0025: os repositórios da própria Esteira ficam fora do esquema.
        private async Task<bool> DaPropriaEsteiraAsync(long projetoId, CancellationToken ct)
            => (await projetos.ObterPorIdAsync(projetoId, ct))?.DaPropriaEsteira == true;

        private void Auditar(ContextoDaOrquestracao contexto, FluxoEntity fluxo, AmbienteDeploy ambiente, string verbo)
            => auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null, new { ambiente = EnumKebab.Texto(ambiente), acao = verbo },
                new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Entrega, Origem: contexto.Origem, Verbo: verbo, ObjetoCodigo: EnumKebab.Texto(ambiente)));
    }
}
