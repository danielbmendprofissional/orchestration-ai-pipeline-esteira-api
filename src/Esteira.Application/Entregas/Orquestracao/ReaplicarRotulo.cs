using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MediatR;

namespace Esteira.Application.Entregas.Orquestracao
{
    // E4b.6 (critério 14): reaplica o rótulo que falhou. Só Publicador ou MOR; o estado vem do predicado único `RegrasDaVersao`.
    public sealed record ReaplicarRotuloCommand(Guid EntregaId, Guid FluxoId) : IRequest<Result>;

    // Autorização parte da Aplicação da Entrega do registro: inexistente e sem papel respondem o mesmo 404; papel sem a ação, 403.
    // Tentativa, Ação nova (outbox, pelo orquestrador) e auditoria saem na mesma transação.
    public sealed class ReaplicarRotuloHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IAcaoBotRepositorio acoes,
        IOrquestradorDoFluxo orquestrador, IUnitOfWork uow, IAuditoria auditoria, IUsuarioAtual usuario,
        IOpcoesDaOrquestracao opcoes, TimeProvider relogio) : IRequestHandler<ReaplicarRotuloCommand, Result>
    {
        private static readonly Erro Invalida = OrquestracaoErros.RotuloReaplicacaoInvalida;

        public async Task<Result> Handle(ReaplicarRotuloCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            if (entrega is null || fluxo is null)
                return Result.Falha(EntregaErros.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return Result.Falha(EntregaErros.NaoEncontrada);
            if (!permissao.Pode(OperacaoAplicacao.ReaplicarRotulo))
                return Result.Falha(AprovacaoErros.SemPermissao);

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            var agora = relogio.GetUtcNow().UtcDateTime;
            var atual = await acoes.ObterPorChaveAsync(
                AcaoBotEntity.MontarChaveDeFluxo(entrega.AplicacaoId, fluxo.Id, TipoAcaoBot.Rotular, AmbienteDeploy.Producao, fluxo.TentativasDeRotulo), cancellationToken);
            var prazo = TimeSpan.FromMinutes(opcoes.PrazoDaReexecucaoMinutos > 0 ? opcoes.PrazoDaReexecucaoMinutos : 15);
            if (!RegrasDaVersao.ReaplicacaoValida(fluxo, atual, agora, prazo))
                return Result.Falha(Invalida);

            await uow.BeginTransactionAsync();
            try
            {
                // Ação esgotada sem webhook (`falhou` sem RotuloFalhouEm) também vale: o mesmo critério de EstadoDoRotulo.
                var preparado = fluxo.PrepararReaplicacaoDoRotulo(
                    acaoFalhou: atual?.Estado is EstadoAcaoBot.Falhou or EstadoAcaoBot.Cancelada || RegrasDaVersao.RotuloPreso(fluxo, atual, agora, prazo));
                if (!preparado.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return preparado;
                }

                var pedido = await orquestrador.AoConcluirProducaoAsync(new ContextoDaOrquestracao(entrega.AplicacaoId, pessoa.Id), fluxo.Id, cancellationToken, exigirPedido: true);
                if (!pedido.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return pedido;
                }

                auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou,
                    new { rotuloTentativa = fluxo.TentativasDeRotulo - 1 }, new { rotuloTentativa = fluxo.TentativasDeRotulo },
                    new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Entrega, UsuarioNome: pessoa.Nome,
                        Verbo: "Reaplicou o rótulo da versão", ObjetoCodigo: fluxo.PublicId.ToString()));

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Webhook do rotulo ou outro Reaplicar gravou antes: o vencedor prevalece e o rótulo já não está no estado de reaplicar.
                await uow.RollbackAsync();
                return Result.Falha(Invalida);
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            return Result.Sucesso();
        }
    }
}
