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
    public sealed record ExcluirFatiaCommand(Guid AplicacaoId, string? CodigoFatia, string? Motivo) : IRequest<Result<FatiaExcluidaDto>>;

    // `Estado` em kebab-case: excluida.
    public sealed record FatiaExcluidaDto(string CodigoFatia, string Estado, bool? SemFlag = null);

    // E7b.4: Excluir a Fatia aguardando liberação. A autorização parte da Aplicação da rota: inexistente e sem papel respondem o mesmo 404; papel sem
    // a ação (Aprovador de negócio ou MOR), 403. Uma única transação; a corrida (token da Liberação, índice único) vira 409, nunca 500.
    public sealed class ExcluirFatiaHandler(
        IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle, IUnitOfWork uow, IUsuarioAtual usuario,
        IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos, ILiberacaoRepositorio liberacoes, ILogger<ExcluirFatiaHandler>? log = null, IOpcoesDaEntrega? opcoes = null, IFatiaProntaParaExcluir? pronta = null)
        : IRequestHandler<ExcluirFatiaCommand, Result<FatiaExcluidaDto>>
    {
        public async Task<Result<FatiaExcluidaDto>> Handle(ExcluirFatiaCommand request, CancellationToken cancellationToken)
        {
            var aplicacaoId = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (aplicacaoId is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(aplicacaoId.Value, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return AutorizacaoAplicacao.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.ExcluirFatia))
                return AutorizacaoAplicacao.PapelInsuficiente;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Esteira.Application.Fatias.Decisoes.DecisaoErros.PessoaNaoRegistrada;

            var codigo = (request.CodigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var contexto = new ContextoDaLiberacao(aplicacaoId.Value, pessoa.Id, usuario.Id, usuario.Nome, usuario.EhMor);

            // E8.2: sem LiberacaoDaFatia a Fatia só pode ser Pronta. Relê o GitLab antes da transação; sem E8 segue como na E7b.
            FatiaProntaLida? lida = null;
            if (opcoes?.E8Ligada == true && pronta is not null && await liberacoes.ObterAsync(aplicacaoId.Value, codigo, cancellationToken) is null)
            {
                var leitura = await pronta.LerAsync(request.AplicacaoId, codigo, cancellationToken);
                if (!leitura.IsSuccess)
                    return Result<FatiaExcluidaDto>.Falha([.. leitura.Errors]);
                lida = leitura.Value;
            }

            await uow.BeginTransactionAsync();
            try
            {
                var feito = lida is null
                    ? await controle.ExcluirAsync(codigo, request.Motivo, contexto, cancellationToken)
                    : await controle.ExcluirProntaAsync(lida.Codigo, lida.SemFlag, request.Motivo, contexto, cancellationToken);
                if (!feito.IsSuccess)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    return Result<FatiaExcluidaDto>.Falha([.. feito.Errors]);
                }

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                await uow.RollbackAsync();
                uow.DescartarRastreamento();
                return lida is null ? LiberacaoErros.Conflito : ExclusaoErros.Conflito;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            if (lida is not null)
                return Result<FatiaExcluidaDto>.Sucesso(new FatiaExcluidaDto(lida.Codigo, "excluida", lida.SemFlag));

            var liberacao = await liberacoes.ObterAsync(aplicacaoId.Value, codigo, cancellationToken);
            await PublicarAsync(request.AplicacaoId, liberacao, codigo, cancellationToken);
            return Result<FatiaExcluidaDto>.Sucesso(new FatiaExcluidaDto(codigo, EnumKebab.Texto(liberacao?.Estado ?? EstadoLiberacao.Excluida)));
        }

        // Depois do commit. Falha do tempo real nunca desfaz o comando.
        private async Task PublicarAsync(Guid aplicacaoPublica, LiberacaoDaFatiaEntity? liberacao, string codigo, CancellationToken ct)
        {
            try
            {
                var entrega = liberacao is null ? null : await liberacoes.ObterEntregaAsync(liberacao.EntregaId, ct);
                var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.Vivo);
                if (entrega is null || fluxo is null)
                    return;
                await eventos.PublicarAsync(new EntregaAtualizada(aplicacaoPublica, entrega.PublicId, fluxo.PublicId, "prd", EnumKebab.Texto(fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "Excluir a Fatia {Fatia} gravado, mas a publicação do evento falhou", codigo);
            }
        }
    }
}
