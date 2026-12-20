using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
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
    public sealed record LiberarDepoisCommand(Guid AplicacaoId, string? CodigoFatia, string? MotivoAutoaprovacao) : IRequest<Result<FatiaLiberadaDepoisDto>>;

    // `Estado` em kebab-case: liberando (a pipeline flag aplica) ou liberada (Fatia só da própria Esteira).
    public sealed record FatiaLiberadaDepoisDto(string CodigoFatia, string Estado);

    // E7b.2: Liberar depois. A autorização parte da Aplicação da rota: inexistente e sem papel respondem o mesmo 404; papel sem a ação
    // (Aprovador de negócio ou MOR), 403. Uma única transação; a corrida (token do flag, índice único) vira 409, nunca 500.
    public sealed class LiberarDepoisHandler(
        IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle, IUnitOfWork uow, IUsuarioAtual usuario,
        IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos, ILiberacaoRepositorio liberacoes, ILogger<LiberarDepoisHandler>? log = null)
        : IRequestHandler<LiberarDepoisCommand, Result<FatiaLiberadaDepoisDto>>
    {
        public async Task<Result<FatiaLiberadaDepoisDto>> Handle(LiberarDepoisCommand request, CancellationToken cancellationToken)
        {
            var aplicacaoId = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (aplicacaoId is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(aplicacaoId.Value, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return AutorizacaoAplicacao.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.LiberarFatia))
                return AutorizacaoAplicacao.PapelInsuficiente;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Esteira.Application.Fatias.Decisoes.DecisaoErros.PessoaNaoRegistrada;

            var codigo = (request.CodigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var contexto = new ContextoDaLiberacao(aplicacaoId.Value, pessoa.Id, usuario.Id, usuario.Nome, usuario.EhMor, request.MotivoAutoaprovacao);

            await uow.BeginTransactionAsync();
            try
            {
                var feito = await controle.LiberarDepoisAsync(codigo, contexto, cancellationToken);
                if (!feito.IsSuccess)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    return Result<FatiaLiberadaDepoisDto>.Falha([.. feito.Errors]);
                }

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Outro comando sobre a mesma Fatia (ou o webhook) gravou antes: o vencedor prevalece e esta chamada perde.
                await uow.RollbackAsync();
                uow.DescartarRastreamento();
                return LiberacaoErros.Conflito;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            var liberacao = await liberacoes.ObterAsync(aplicacaoId.Value, codigo, cancellationToken);
            await PublicarAsync(request.AplicacaoId, liberacao, codigo, cancellationToken);
            return Result<FatiaLiberadaDepoisDto>.Sucesso(new FatiaLiberadaDepoisDto(codigo, EnumKebab.Texto(liberacao?.Estado ?? EstadoLiberacao.Liberando)));
        }

        // Depois do commit. Falha do tempo real nunca desfaz o comando.
        private async Task PublicarAsync(Guid aplicacaoPublica, LiberacaoDaFatiaEntity? liberacao, string codigo, CancellationToken ct)
        {
            try
            {
                var entrega = liberacao is null ? null : await liberacoes.ObterEntregaAsync(liberacao.EntregaId, ct);
                var fluxo = entrega?.Fluxos.FirstOrDefault(f => !f.Superado);
                if (entrega is null || fluxo is null)
                    return;
                await eventos.PublicarAsync(new EntregaAtualizada(aplicacaoPublica, entrega.PublicId, fluxo.PublicId, "prd", EnumKebab.Texto(fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "Liberar depois da Fatia {Fatia} gravado, mas a publicação do evento falhou", codigo);
            }
        }
    }
}
