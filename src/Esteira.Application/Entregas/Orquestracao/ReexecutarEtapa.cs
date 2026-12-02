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

namespace Esteira.Application.Entregas.Orquestracao
{
    // Reexecutar (E4.5, critério 15): a Etapa `falhou` volta a disparar. qa/hml: Aprovador técnico; prd: Publicador; MOR em todas.
    // `Etapa` é o nome da rota (qa|hml|prd; a rota nem casa com outro nome).
    public sealed record ReexecutarEtapaCommand(Guid EntregaId, Guid FluxoId, string Etapa, bool Reconstruir = false) : IRequest<Result>;

    // Autorização parte da Aplicação da Entrega do registro: inexistente e sem papel respondem o mesmo 404; papel sem a ação, 403.
    // Etapa, Ação do bot e auditoria saem numa transação só (o orquestrador roda dentro dela).
    public sealed class ReexecutarEtapaHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IOrquestradorDoFluxo orquestrador,
        IUnitOfWork uow, IUsuarioAtual usuario) : IRequestHandler<ReexecutarEtapaCommand, Result>
    {
        public async Task<Result> Handle(ReexecutarEtapaCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            if (entrega is null || fluxo is null || !Enum.TryParse<EtapaDoFluxo>(request.Etapa, ignoreCase: true, out var nome)
                || nome is not (EtapaDoFluxo.Qa or EtapaDoFluxo.Hml or EtapaDoFluxo.Prd))
                return Result.Falha(EntregaErros.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return Result.Falha(EntregaErros.NaoEncontrada);
            if (!permissao.Pode(PermissoesDoFluxo.OperacaoDeReexecutar(nome)))
                return Result.Falha(AprovacaoErros.SemPermissao);
            // E4.8: reconstruir a imagem exige poder reexecutar a Etapa (acima) E ser Aprovador técnico ou MOR: na prd, Publicador sozinho ou Aprovador técnico sozinho recebem 403.
            if (request.Reconstruir && !permissao.Pode(OperacaoAplicacao.Reexecutar))
                return Result.Falha(AprovacaoErros.SemPermissao);

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            await uow.BeginTransactionAsync();
            try
            {
                var feito = await orquestrador.ReexecutarAsync(new ContextoDaOrquestracao(entrega.AplicacaoId, pessoa.Id), fluxo, fluxo.Etapa(nome), cancellationToken, request.Reconstruir);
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
                // Webhook, esteira-abrir, Superado ou outro Reexecutar gravou a Etapa antes: o vencedor prevalece e a Etapa já não está falhou.
                await uow.RollbackAsync();
                return Result.Falha(OrquestracaoErros.ReexecucaoInvalida);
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
