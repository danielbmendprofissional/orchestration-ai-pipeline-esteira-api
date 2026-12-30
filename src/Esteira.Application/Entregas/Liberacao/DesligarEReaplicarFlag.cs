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
    public sealed record DesligarFlagCommand(Guid AplicacaoId, string? CodigoFatia, string? Motivo, Guid? ProjetoId = null) : IRequest<Result<FlagAlteradoDto>>;

    public sealed record ReaplicarFlagCommand(Guid AplicacaoId, string? CodigoFatia) : IRequest<Result<FlagAlteradoDto>>;

    // A leitura completa da Entrega é da E7.6; aqui só a Aplicação e a Fatia que o comando atingiu.
    public sealed record FlagAlteradoDto(Guid AplicacaoId, string CodigoFatia);

    // E7.4 (critérios 14 a 16): Desligar e Reaplicar o flag. A autorização parte da Aplicação da rota: inexistente e sem papel respondem o mesmo 404;
    // papel sem a ação (Aprovador de negócio, Publicador ou MOR), 403. O comando, as Ações e a auditoria saem numa única transação; a corrida
    // (token do flag, índices únicos) vira 409, nunca 500.
    public abstract class AlterarFlagHandler(
        IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle, IUnitOfWork uow, IUsuarioAtual usuario,
        IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos, ILiberacaoRepositorio liberacoes, ILogger? log)
    {
        protected IControleDeFlags Controle => controle;

        protected async Task<Result<FlagAlteradoDto>> ExecutarAsync(
            Guid aplicacaoPublica, string? codigoFatia,
            Func<string, ContextoDaLiberacao, CancellationToken, Task<Result>> comando, CancellationToken ct)
        {
            var aplicacaoId = await acesso.ResolverIdAsync(aplicacaoPublica, ct);
            if (aplicacaoId is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(aplicacaoId.Value, ct);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return AutorizacaoAplicacao.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.AlterarFlag))
                return AutorizacaoAplicacao.PapelInsuficiente;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, ct);
            if (pessoa is null)
                return Esteira.Application.Fatias.Decisoes.DecisaoErros.PessoaNaoRegistrada;

            var codigo = (codigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            var contexto = new ContextoDaLiberacao(aplicacaoId.Value, pessoa.Id, usuario.Id, usuario.Nome, usuario.EhMor);

            await uow.BeginTransactionAsync();
            try
            {
                var feito = await comando(codigo, contexto, ct);
                if (!feito.IsSuccess)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    return Result<FlagAlteradoDto>.Falha([.. feito.Errors]);
                }

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Outro comando sobre o mesmo flag (ou o webhook) gravou antes: o vencedor prevalece e esta chamada perde.
                await uow.RollbackAsync();
                uow.DescartarRastreamento();
                return LiberacaoErros.Conflito;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            await PublicarAsync(aplicacaoId.Value, aplicacaoPublica, codigo, ct);
            return Result<FlagAlteradoDto>.Sucesso(new FlagAlteradoDto(aplicacaoPublica, codigo));
        }

        // Depois do commit. Falha do tempo real nunca desfaz o comando.
        private async Task PublicarAsync(long aplicacaoId, Guid aplicacaoPublica, string codigo, CancellationToken ct)
        {
            try
            {
                var liberacao = await liberacoes.ObterAsync(aplicacaoId, codigo, ct);
                var entrega = liberacao is null ? null : await liberacoes.ObterEntregaAsync(liberacao.EntregaId, ct);
                var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.Vivo);
                if (entrega is null || fluxo is null)
                    return;
                await eventos.PublicarAsync(new EntregaAtualizada(aplicacaoPublica, entrega.PublicId, fluxo.PublicId, "prd", EnumKebab.Texto(fluxo.Etapa(EtapaDoFluxo.Prd).Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "Comando de flag da Fatia {Fatia} gravado, mas a publicação do evento falhou", codigo);
            }
        }
    }

    public sealed class DesligarFlagHandler(
        IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle, IUnitOfWork uow, IUsuarioAtual usuario,
        IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos, ILiberacaoRepositorio liberacoes, ILogger<DesligarFlagHandler>? log = null)
        : AlterarFlagHandler(autorizacao, pessoas, controle, uow, usuario, acesso, eventos, liberacoes, log), IRequestHandler<DesligarFlagCommand, Result<FlagAlteradoDto>>
    {
        public Task<Result<FlagAlteradoDto>> Handle(DesligarFlagCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.AplicacaoId, request.CodigoFatia, (codigo, contexto, ct) => Controle.DesligarAsync(codigo, request.Motivo, contexto with { SoNoProjeto = request.ProjetoId }, ct), cancellationToken);
    }

    public sealed class ReaplicarFlagHandler(
        IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle, IUnitOfWork uow, IUsuarioAtual usuario,
        IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos, ILiberacaoRepositorio liberacoes, ILogger<ReaplicarFlagHandler>? log = null)
        : AlterarFlagHandler(autorizacao, pessoas, controle, uow, usuario, acesso, eventos, liberacoes, log), IRequestHandler<ReaplicarFlagCommand, Result<FlagAlteradoDto>>
    {
        public Task<Result<FlagAlteradoDto>> Handle(ReaplicarFlagCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.AplicacaoId, request.CodigoFatia, (codigo, contexto, ct) => Controle.ReaplicarAsync(codigo, contexto, ct), cancellationToken);
    }
}
