using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Eventos;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Liberacao
{
    public sealed record ReexecutarLiberacaoCommand(Guid EntregaId, string? CodigoFatia) : IRequest<Result<LiberacaoDecididaDto>>;

    // E7.3 (critério 13): Reexecutar a Liberação de uma Fatia em falha-ao-liberar. Mesmo papel da decisão (Aprovador de negócio ou MOR);
    // Entrega inexistente e sem papel respondem o mesmo 404. A nova Ação, o flag e a Fatia saem numa única transação; a corrida vira 409.
    public sealed class ReexecutarLiberacaoHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle,
        IUnitOfWork uow, IUsuarioAtual usuario, IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos,
        ILogger<ReexecutarLiberacaoHandler>? log = null) : IRequestHandler<ReexecutarLiberacaoCommand, Result<LiberacaoDecididaDto>>
    {
        public async Task<Result<LiberacaoDecididaDto>> Handle(ReexecutarLiberacaoCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            if (entrega is null)
                return EntregaErros.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.LiberarFatia))
                return AutorizacaoAplicacao.PapelInsuficiente;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Esteira.Application.Fatias.Decisoes.DecisaoErros.PessoaNaoRegistrada;

            var codigo = (request.CodigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var contexto = new ContextoDaLiberacao(entrega.AplicacaoId, pessoa.Id, usuario.Id, usuario.Nome, usuario.EhMor);

            await uow.BeginTransactionAsync();
            try
            {
                var reexecutada = await controle.ReexecutarLiberacaoAsync(entrega, codigo, contexto, cancellationToken);
                if (!reexecutada.IsSuccess)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    return Result<LiberacaoDecididaDto>.Falha([.. reexecutada.Errors]);
                }

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Outra reexecução (ou o webhook) gravou antes: o vencedor prevalece e esta chamada perde.
                await uow.RollbackAsync();
                uow.DescartarRastreamento();
                return LiberacaoErros.Conflito;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            await PublicarAsync(entrega, cancellationToken);

            var estado = entrega.EstadoComLiberacao(entrega.Situacao == SituacaoEntrega.Encerrada ? [] : [EstadoLiberacao.Liberando]).Estado;
            return Result<LiberacaoDecididaDto>.Sucesso(new LiberacaoDecididaDto(entrega.PublicId, EnumKebab.Texto(estado), [codigo]));
        }

        // Depois do commit. Falha do tempo real nunca desfaz a reexecução.
        private async Task PublicarAsync(EntregaEntity entrega, CancellationToken ct)
        {
            try
            {
                var aplicacao = await acesso.ObterPublicIdAsync(entrega.AplicacaoId, ct);
                var fluxo = entrega.Fluxos.FirstOrDefault(f => !f.Superado);
                if (aplicacao is null || fluxo is null)
                    return;
                await eventos.PublicarAsync(new EntregaAtualizada(aplicacao.Value, entrega.PublicId, fluxo.PublicId, "prd", EnumKebab.Texto(fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "Reexecução da Liberação da Entrega {EntregaId} gravada, mas a publicação do evento falhou", entrega.PublicId);
            }
        }
    }
}
