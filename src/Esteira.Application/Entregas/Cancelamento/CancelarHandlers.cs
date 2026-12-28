using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Cancelamento
{
    // E6.2. Destino (`reverter`|`absorver`), motivo (10 a 2000) e escopo (`entrega-inteira`|`desvincular`) chegam como texto: o handler traduz e recusa
    // com 400 o que não for do vocabulário. Só Publicador ou MOR (`CancelarFluxo`/`ReverterProducao`, E6.5); a Aplicação do registro decide
    // (inexistente e sem papel = 404; papel sem a ação = 403). A regra de autoaprovação da E3 não se aplica: cancelar é socorro.
    public sealed record CancelarFluxoCommand(Guid EntregaId, Guid FluxoId, string? Destino, string? Motivo, string? Escopo) : IRequest<Result>;

    public sealed record CancelarEntregaCommand(Guid EntregaId, string? Destino, string? Motivo) : IRequest<Result>;

    internal static class CancelarComum
    {
        public static Result<DestinoDoCodigo> Destino(string? texto) => texto?.Trim().ToLowerInvariant() switch
        {
            "reverter" => Result<DestinoDoCodigo>.Sucesso(DestinoDoCodigo.Reverter),
            "absorver" => Result<DestinoDoCodigo>.Sucesso(DestinoDoCodigo.Absorver),
            _ => Result<DestinoDoCodigo>.Falha(CancelamentoErros.DestinoInvalido)
        };

        public static Result<EscopoDoCancelamento?> Escopo(string? texto) => texto?.Trim().ToLowerInvariant() switch
        {
            null or "" => Result<EscopoDoCancelamento?>.Sucesso(null),
            "entrega-inteira" => Result<EscopoDoCancelamento?>.Sucesso(EscopoDoCancelamento.EntregaInteira),
            "desvincular" => Result<EscopoDoCancelamento?>.Sucesso(EscopoDoCancelamento.Desvincular),
            _ => Result<EscopoDoCancelamento?>.Falha(CancelamentoErros.EscopoInvalido)
        };

        // Entrega e Aplicação do registro: 404 igual para inexistente e sem papel; papel sem a ação, 403.
        public static async Task<Result> AutorizarAsync(
            EntregaEntity? entrega, IAutorizacaoAplicacao autorizacao, CancellationToken ct)
        {
            if (entrega is null)
                return Result.Falha(EntregaErros.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, ct);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return Result.Falha(EntregaErros.NaoEncontrada);

            return permissao.Pode(OperacaoAplicacao.CancelarFluxo) ? Result.Sucesso() : Result.Falha(AprovacaoErros.SemPermissao);
        }

        // Tudo numa transação: o que o cancelamento gravou (Fluxo, Fatias, Ação do bot, filas) sai junto ou não sai. A corrida com outra decisão sobre o
        // mesmo Fluxo (aprovar, confirmar, Atalho, Substituir, webhook) perde para o vencedor: 409, nunca 500.
        public static async Task<Result> NaTransacaoAsync(IUnitOfWork uow, Func<Task<Result>> cancelar)
        {
            await uow.BeginTransactionAsync();
            try
            {
                var feito = await cancelar();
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
                await uow.RollbackAsync();
                return Result.Falha(CancelamentoErros.FluxoInvalido);
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            return Result.Sucesso();
        }
    }

    public sealed class CancelarFluxoHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, ICancelamentoDeFluxo cancelamento,
        IUnitOfWork uow, IUsuarioAtual usuario, Esteira.Application.Eventos.IPublicadorDeEventos? eventos = null,
        IAcessoAplicacaoQuery? acessoQuery = null) : IRequestHandler<CancelarFluxoCommand, Result>
    {
        public async Task<Result> Handle(CancelarFluxoCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            var autorizado = await CancelarComum.AutorizarAsync(fluxo is null ? null : entrega, autorizacao, cancellationToken);
            if (!autorizado.IsSuccess)
                return autorizado;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            // Texto de pessoa (motivo) nunca vai ao log. Depois da autorização, para não revelar nada a quem não pode.
            var destino = CancelarComum.Destino(request.Destino);
            if (!destino.IsSuccess)
                return Result.Falha([.. destino.Errors]);
            var escopo = CancelarComum.Escopo(request.Escopo);
            if (!escopo.IsSuccess)
                return Result.Falha([.. escopo.Errors]);

            var feito = await CancelarComum.NaTransacaoAsync(uow, () => cancelamento.CancelarFluxoAsync(
                new ContextoDaOrquestracao(entrega!.AplicacaoId, pessoa.Id), entrega, fluxo!, destino.Value, request.Motivo, escopo.Value,
                new AutorDoCancelamento(usuario.Id, pessoa.Nome), cancellationToken));
            if (feito.IsSuccess)
                await EventoDaEntregaE6.PublicarAsync(eventos, acessoQuery, entrega!, fluxo, "cancelado", cancellationToken);
            return feito;
        }
    }

    public sealed class CancelarEntregaHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, ICancelamentoDeFluxo cancelamento,
        IUnitOfWork uow, IUsuarioAtual usuario, Esteira.Application.Eventos.IPublicadorDeEventos? eventos = null,
        IAcessoAplicacaoQuery? acessoQuery = null) : IRequestHandler<CancelarEntregaCommand, Result>
    {
        public async Task<Result> Handle(CancelarEntregaCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var autorizado = await CancelarComum.AutorizarAsync(entrega, autorizacao, cancellationToken);
            if (!autorizado.IsSuccess)
                return autorizado;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            var destino = CancelarComum.Destino(request.Destino);
            if (!destino.IsSuccess)
                return Result.Falha([.. destino.Errors]);

            var feito = await CancelarComum.NaTransacaoAsync(uow, () => cancelamento.CancelarEntregaAsync(
                new ContextoDaOrquestracao(entrega!.AplicacaoId, pessoa.Id), entrega, destino.Value, request.Motivo,
                new AutorDoCancelamento(usuario.Id, pessoa.Nome), cancellationToken));
            if (feito.IsSuccess)
                await EventoDaEntregaE6.PublicarAsync(eventos, acessoQuery, entrega!, null, "cancelado", cancellationToken);
            return feito;
        }
    }
}
