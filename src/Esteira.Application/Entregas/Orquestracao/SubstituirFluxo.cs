using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Orquestracao
{
    // Substituir (hml): o Fluxo da fila toma o hml; o ocupante vira Superado. Só Publicador ou MOR.
    public sealed record SubstituirFluxoCommand(Guid EntregaId, Guid FluxoId) : IRequest<Result>;

    // Autorização parte da Aplicação da Entrega do registro: inexistente e sem papel respondem o mesmo 404; papel sem a ação, 403.
    // Reserva, Superado e Ação do bot saem numa transação só (o orquestrador roda dentro dela).
    public sealed class SubstituirFluxoHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IOrquestradorDoFluxo orquestrador,
        IUnitOfWork uow, IAuditoria auditoria, IUsuarioAtual usuario, TimeProvider relogio) : IRequestHandler<SubstituirFluxoCommand, Result>
    {
        public async Task<Result> Handle(SubstituirFluxoCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            if (entrega is null || fluxo is null)
                return Result.Falha(EntregaErros.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return Result.Falha(EntregaErros.NaoEncontrada);
            if (!permissao.Pode(OperacaoAplicacao.Substituir))
                return Result.Falha(AprovacaoErros.SemPermissao);

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            await uow.BeginTransactionAsync();
            try
            {
                var feito = await orquestrador.SubstituirAsync(new ContextoDaOrquestracao(entrega.AplicacaoId, pessoa.Id), fluxo, cancellationToken);
                if (!feito.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return feito;
                }

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Liberação normal, outro Substituir ou decisão sobre o ocupante ganhou a corrida: o vencedor prevalece.
                await uow.RollbackAsync();
                return Result.Falha(AprovacaoErros.EstadoInvalido);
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
