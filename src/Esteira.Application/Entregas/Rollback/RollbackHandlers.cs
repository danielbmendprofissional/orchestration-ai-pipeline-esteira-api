using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Rollback
{
    // E6.3. Motivo e `ignorarContract` chegam anuláveis: a ausência cai nos erros de domínio (400), não no binding. Só Publicador ou MOR
    // (a mesma operação do Substituir, E4); a Aplicação do registro decide (inexistente e sem papel = 404; papel sem a ação = 403).
    // A regra de autoaprovação da E3 não se aplica: reverter é socorro.
    public sealed record PedirRollbackCommand(Guid EntregaId, Guid FluxoId, string? Motivo, bool? IgnorarContract, string? MotivoContract) : IRequest<Result>;

    public sealed record VoltarEntregaCommand(Guid EntregaId, string? Motivo, bool? IgnorarContract, string? MotivoContract) : IRequest<Result>;

    internal static class RollbackComum
    {
        // 404 igual para Entrega inexistente e sem papel na Aplicação; papel sem a ação, 403. Devolve se a pessoa é MOR (só ele ignora `contract`).
        public static async Task<Result<bool>> AutorizarAsync(EntregaEntity? entrega, IAutorizacaoAplicacao autorizacao, CancellationToken ct)
        {
            if (entrega is null)
                return Result<bool>.Falha(EntregaErros.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, ct);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return Result<bool>.Falha(EntregaErros.NaoEncontrada);

            return permissao.Pode(OperacaoAplicacao.Substituir) ? Result<bool>.Sucesso(permissao.EhMor) : Result<bool>.Falha(AprovacaoErros.SemPermissao);
        }

        // Tudo numa transação: o que o rollback gravou (Rollback, Fluxo, flags, Liberações, Ação do bot) sai junto ou não sai. Dois pedidos no mesmo
        // Projeto (índice único) ou outra decisão sobre o mesmo Fluxo/flag (token de concorrência) perdem para o vencedor: 409, nunca 500.
        public static async Task<Result> NaTransacaoAsync(IUnitOfWork uow, Func<Task<Result>> pedir)
        {
            await uow.BeginTransactionAsync();
            try
            {
                var feito = await pedir();
                if (!feito.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return feito;
                }

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (ViolacaoDeUnicidadeException)
            {
                await uow.RollbackAsync();
                return Result.Falha(RollbackErros.ProjetoEmRollback);
            }
            catch (ConcorrenciaOtimistaException)
            {
                await uow.RollbackAsync();
                return Result.Falha(RollbackErros.Conflito);
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            return Result.Sucesso();
        }
    }

    public sealed class PedirRollbackHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IRollbackDeProducao rollback,
        IUnitOfWork uow, IUsuarioAtual usuario) : IRequestHandler<PedirRollbackCommand, Result>
    {
        public async Task<Result> Handle(PedirRollbackCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            var autorizado = await RollbackComum.AutorizarAsync(fluxo is null ? null : entrega, autorizacao, cancellationToken);
            if (!autorizado.IsSuccess)
                return Result.Falha([.. autorizado.Errors]);

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            // Texto de pessoa (motivo) nunca vai ao log.
            var contexto = new ContextoDoRollback(entrega!.AplicacaoId, pessoa.Id, usuario.Id, pessoa.Nome, autorizado.Value);
            return await RollbackComum.NaTransacaoAsync(uow, () => rollback.PedirAsync(
                contexto, fluxo!, request.Motivo, request.IgnorarContract ?? false, request.MotivoContract, cancellationToken));
        }
    }

    public sealed class VoltarEntregaHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IRollbackDeProducao rollback,
        IUnitOfWork uow, IUsuarioAtual usuario) : IRequestHandler<VoltarEntregaCommand, Result>
    {
        public async Task<Result> Handle(VoltarEntregaCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var autorizado = await RollbackComum.AutorizarAsync(entrega, autorizacao, cancellationToken);
            if (!autorizado.IsSuccess)
                return Result.Falha([.. autorizado.Errors]);

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            var contexto = new ContextoDoRollback(entrega!.AplicacaoId, pessoa.Id, usuario.Id, pessoa.Nome, autorizado.Value);
            return await RollbackComum.NaTransacaoAsync(uow, () => rollback.VoltarEntregaAsync(
                contexto, entrega, request.Motivo, request.IgnorarContract ?? false, request.MotivoContract, cancellationToken));
        }
    }
}
