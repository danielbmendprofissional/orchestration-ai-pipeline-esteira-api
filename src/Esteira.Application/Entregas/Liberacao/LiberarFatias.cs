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
    // `Fatias` anulável de propósito: a ausência cai em liberacao.corpo-invalido (422), não em 400 de binding. Lista vazia é válida.
    public sealed record LiberarFatiasCommand(Guid EntregaId, IReadOnlyList<string>? Fatias, string? Motivo = null,
        IReadOnlyList<ProjetoRetido>? Retidos = null) : IRequest<Result<LiberacaoDecididaDto>>;

    // A leitura completa da Entrega é da E7.6; aqui só o que a decisão fixou. `Estado` em kebab-case (concluida, em-andamento).
    public sealed record LiberacaoDecididaDto(Guid EntregaId, string Estado, IReadOnlyList<string> Fatias);

    // E7.2: Liberar. A autorização parte da Aplicação da Entrega do REGISTRO: Entrega inexistente e pessoa sem papel respondem o mesmo 404;
    // papel sem a ação (Aprovador de negócio ou MOR), 403. A decisão, as Ações e a auditoria saem numa única transação. A corrida
    // (token da Entrega, índices únicos) vira 409, nunca 500.
    public sealed class LiberarFatiasHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle,
        IUnitOfWork uow, IUsuarioAtual usuario, IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos,
        ILogger<LiberarFatiasHandler>? log = null) : IRequestHandler<LiberarFatiasCommand, Result<LiberacaoDecididaDto>>
    {
        public async Task<Result<LiberacaoDecididaDto>> Handle(LiberarFatiasCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            if (entrega is null)
                return EntregaErros.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.LiberarFatia))
                return AutorizacaoAplicacao.PapelInsuficiente;

            if (request.Fatias is null)
                return LiberacaoErros.CorpoInvalido;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Esteira.Application.Fatias.Decisoes.DecisaoErros.PessoaNaoRegistrada;

            var codigos = request.Fatias.Select(f => (f ?? string.Empty).Trim().ToUpperInvariant()).Distinct().ToList();
            var contexto = new ContextoDaLiberacao(entrega.AplicacaoId, pessoa.Id, usuario.Id, usuario.Nome, usuario.EhMor, request.Motivo, request.Retidos);

            await uow.BeginTransactionAsync();
            try
            {
                var decidida = await controle.DecidirLiberacaoAsync(entrega, codigos, contexto, cancellationToken);
                if (!decidida.IsSuccess)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    return Result<LiberacaoDecididaDto>.Falha([.. decidida.Errors]);
                }

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Outra decisão (ou o webhook) gravou antes: o vencedor prevalece e esta chamada perde.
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

            // Estado real depois do Decidir: Entrega encerrada = concluída (nenhuma Fatia a esperar); senão há Fatia liberando.
            var estado = entrega.EstadoComLiberacao(entrega.Situacao == SituacaoEntrega.Encerrada ? [] : codigos.Select(_ => EstadoLiberacao.Liberando).ToList()).Estado;
            return Result<LiberacaoDecididaDto>.Sucesso(new LiberacaoDecididaDto(entrega.PublicId, EnumKebab.Texto(estado), codigos));
        }

        // Depois do commit. Falha do tempo real nunca desfaz a decisão.
        private async Task PublicarAsync(EntregaEntity entrega, CancellationToken ct)
        {
            try
            {
                var aplicacao = await acesso.ObterPublicIdAsync(entrega.AplicacaoId, ct);
                var fluxo = entrega.Fluxos.FirstOrDefault(f => f.Vivo);
                if (aplicacao is null || fluxo is null)
                    return;
                await eventos.PublicarAsync(new EntregaAtualizada(aplicacao.Value, entrega.PublicId, fluxo.PublicId, "prd", EnumKebab.Texto(fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "Liberação da Entrega {EntregaId} gravada, mas a publicação do evento falhou", entrega.PublicId);
            }
        }
    }
}
