using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Orquestracao
{
    // E4 review: rede de segurança da liberação da produção. O webhook da prd concluida libera a ocupação e promove a fila, mas se perde a
    // corrida ou é recusado duas vezes só grava o status e a produção ficaria ocupada por um Fluxo que já terminou. Cada passada acha as
    // ocupações da produção cujo Fluxo é terminal (prd concluida ou Superado; falhou/bloqueada mantêm por desenho) e as libera pelo mesmo
    // caminho do orquestrador (AoLiberarAsync: solta e promove o próximo da fila), idempotente. Uma passada por ExecutarAsync; quem agenda
    // é o serviço em segundo plano (intervalo `Orquestracao:IntervaloDaReconciliacaoSegundos`).
    public sealed class ReconciliadorDaProducao(
        IOrquestradorDoFluxo orquestrador, IConsultasDaOrquestracao consultas, IEntregaRepositorio entregas, IProjetoRepositorio projetos,
        IUnitOfWork uow, ILogger<ReconciliadorDaProducao> log)
    {
        // Devolve quantas ocupações liberou. Falha numa ocupação (corrida, recusa) desfaz só a dela; a próxima passada tenta de novo.
        public async Task<int> ExecutarAsync(CancellationToken cancellationToken = default)
        {
            if (!orquestrador.Ativo)
                return 0;

            var liberadas = 0;
            foreach (var ocupacao in await consultas.ListarOcupacoesDaProducaoAsync(cancellationToken))
            {
                try
                {
                    if (await LiberarAsync(ocupacao, cancellationToken))
                        liberadas++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Reconciliação da produção: ocupação do Fluxo {Fluxo} não liberada ({Tipo}); tenta na próxima passada.", ocupacao.FluxoId, ex.GetType().Name);
                    await DesfazerAsync();
                }
            }

            return liberadas;
        }

        private async Task<bool> LiberarAsync(OcupacaoAmbienteEntity ocupacao, CancellationToken ct)
        {
            var alvo = await entregas.ObterFluxoParaDisparoAsync(ocupacao.FluxoId, ct);
            if (alvo is null || !alvo.Fluxo.DeveLiberarOcupacao(AmbienteDeploy.Producao, reservouProducao: false))
                return false;

            var projeto = await projetos.ObterPorIdAsync(ocupacao.ProjetoId, ct);
            var pessoaId = await consultas.ObterAbertaPorDoFluxoAsync(ocupacao.FluxoId, ct);
            if (projeto is null || pessoaId is null)
                return false;

            // O orquestrador descarrega gravações parciais (liberação, fila) antes de reservar o próximo: só valem numa transação.
            // Exceção (corrida, banco) sobe para ExecutarAsync, que desfaz a transação e segue com a próxima ocupação.
            await uow.BeginTransactionAsync();
            // Outra passada (ou o webhook) pode ter liberado esta ocupação e promovido o próximo da fila desde que a lista foi lida: soltar esse
            // Fluxo, que está vivo, seria um erro. Só segue se a ocupação listada ainda é a vigente, e o AoLiberarAsync confere de novo na
            // leitura que solta (`SomenteDoFluxo`), porque a outra gravação pode cair entre as duas.
            var vigentes = await consultas.ListarOcupacoesDaProducaoAsync(ct);
            if (!vigentes.Any(o => o.ProjetoId == ocupacao.ProjetoId && o.FluxoId == ocupacao.FluxoId))
            {
                await DesfazerAsync();
                return false;
            }

            var contexto = new ContextoDaOrquestracao(projeto.AplicacaoId, pessoaId.Value, OrigemAuditoria.Bot);
            var liberada = await orquestrador.AoLiberarAsync(
                contexto with { SomenteDoFluxo = ocupacao.FluxoId }, ocupacao.ProjetoId, AmbienteDeploy.Producao, ct);
            // E4b.7: a prd concluída que chega por aqui (webhook perdido) pede a Ação `rotular` como no webhook; idempotente pela chave
            // e inerte sem número, sem Features:E4b ou com o Fluxo Superado.
            if (liberada.IsSuccess && alvo.Fluxo.Etapa(EtapaDoFluxo.Prd).Estado == EstadoEtapa.Concluido)
                liberada = await orquestrador.AoConcluirProducaoAsync(contexto, alvo.Fluxo.Id, ct);
            if (!liberada.IsSuccess)
            {
                log.LogWarning("Reconciliação da produção: Fluxo {Fluxo} não liberado ({Codigo}).", ocupacao.FluxoId, liberada.Errors.FirstOrDefault()?.Code);
                await DesfazerAsync();
                return false;
            }

            await uow.SaveChangesAsync();
            await uow.CommitAsync();
            return true;
        }

        private async Task DesfazerAsync()
        {
            await uow.RollbackAsync();
            uow.DescartarRastreamento();
        }
    }
}
