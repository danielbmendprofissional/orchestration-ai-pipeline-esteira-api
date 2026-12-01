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

namespace Esteira.Application.Entregas.Orquestracao
{
    // E4.3. Não conhece o EF: a violação de unicidade da reserva vira `ambiente.ocupado` no repositório e a perda da corrida da
    // Etapa (token) sobe como ConcorrenciaOtimistaException para quem decide (a transação dele desfaz tudo, inclusive as Ações).
    // `uow.SaveChangesAsync` aqui só descarrega liberação/saída da fila ANTES da reserva seguinte (o índice único não tolera os dois
    // no mesmo lote); continua dentro da transação aberta por quem chamou.
    public sealed class OrquestradorDoFluxo(
        IOpcoesDaOrquestracao opcoes, IOcupacaoAmbienteRepositorio ocupacoes, IFilaAmbienteRepositorio fila, IAcaoBotRepositorio acoes,
        IEntregaRepositorio entregas, IProjetoRepositorio projetos, IUnitOfWork uow, IAuditoria auditoria, IPublishEndpoint publicador,
        TimeProvider relogio) : IOrquestradorDoFluxo
    {
        public bool Ativo => opcoes.E4Ligada;

        public async Task<Result> AoAprovarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, EtapaFluxoEntity etapa, CancellationToken cancellationToken = default)
        {
            if (etapa.Etapa != EtapaDoFluxo.Qa || etapa.Estado != EstadoEtapa.Concluido || await InertoAsync(fluxo, cancellationToken))
                return Result.Sucesso();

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
            if (!Ativo || ambiente == AmbienteDeploy.Qa || await DaPropriaEsteiraAsync(projetoId, cancellationToken))
                return Result.Sucesso();

            var ocupante = await ocupacoes.ObterAsync(projetoId, ambiente, cancellationToken);
            if (ocupante is not null)
            {
                var liberada = await ocupacoes.LiberarAsync(projetoId, ambiente, ocupante.FluxoId, cancellationToken);
                if (!liberada.IsSuccess)
                    return liberada;
            }

            return await PromoverProximoAsync(contexto, projetoId, ambiente, cancellationToken);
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

            var ocupante = await ocupacoes.ObterAsync(fluxo.ProjetoId, AmbienteDeploy.Hml, cancellationToken);
            return ocupante?.FluxoId == fluxo.Id
                ? await AoLiberarAsync(contexto, fluxo.ProjetoId, AmbienteDeploy.Hml, cancellationToken)
                : Result.Sucesso();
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
                    Auditar(contexto, alvo.Fluxo, AmbienteDeploy.Hml, $"foi Superado ao Substituir pelo Fluxo {fluxo.PublicId}");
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

        private async Task<Result> ReservarOuEnfileirarAsync(ContextoDaOrquestracao contexto, FluxoEntity fluxo, AmbienteDeploy ambiente, CancellationToken ct)
        {
            var reserva = await ReservarEPedirAsync(contexto, fluxo, ambiente, ct);
            if (reserva.IsSuccess || reserva.Errors[0].Code != OcupacaoAmbienteEntity.Ocupado().Code)
                return reserva;

            var atual = await ocupacoes.ObterAsync(fluxo.ProjetoId, ambiente, ct);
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

        // O primeiro da fila (FIFO) que ainda vale entra: sai da fila, reserva e Ação, na mesma transação. Superado é descartado.
        private async Task<Result> PromoverProximoAsync(ContextoDaOrquestracao contexto, long projetoId, AmbienteDeploy ambiente, CancellationToken ct)
        {
            foreach (var entrada in await fila.ListarAsync(projetoId, ambiente, ct))
            {
                fila.Remover(entrada);
                var alvo = await entregas.ObterFluxoParaDisparoAsync(entrada.FluxoId, ct);
                if (alvo is null || alvo.Fluxo.Superado)
                    continue;

                // Descarrega a liberação e a saída da fila antes da reserva seguinte (mesma transação).
                await uow.SaveChangesAsync();
                Auditar(contexto, alvo.Fluxo, ambiente, "saiu da fila");
                return await ReservarEPedirAsync(contexto, alvo.Fluxo, ambiente, ct);
            }

            return Result.Sucesso();
        }

        private async Task<bool> InertoAsync(FluxoEntity fluxo, CancellationToken ct)
            => !Ativo || fluxo.Superado || await DaPropriaEsteiraAsync(fluxo.ProjetoId, ct);

        // ADR-0025: os repositórios da própria Esteira ficam fora do esquema.
        private async Task<bool> DaPropriaEsteiraAsync(long projetoId, CancellationToken ct)
            => (await projetos.ObterPorIdAsync(projetoId, ct))?.DaPropriaEsteira == true;

        private void Auditar(ContextoDaOrquestracao contexto, FluxoEntity fluxo, AmbienteDeploy ambiente, string verbo)
            => auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, null, new { ambiente = EnumKebab.Texto(ambiente), acao = verbo },
                new DadosDoRegistro(contexto.AplicacaoId, CategoriaAuditoria.Entrega, Verbo: verbo, ObjetoCodigo: EnumKebab.Texto(ambiente)));
    }
}
