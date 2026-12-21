using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Transaction;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Aplicacoes.Commands.DefinirPrazoLimpeza
{
    public sealed class PrazoLimpezaDto
    {
        public int PrazoDias { get; set; }
    }

    // E8b: PrazoDias nulo restaura 30. Mesma permissão do teto de custo (MOR, OperacaoAplicacao.EditarTetoCusto).
    public sealed record DefinirPrazoLimpezaCommand(Guid AplicacaoId, int? PrazoDias) : IRequest<Result<PrazoLimpezaDto>>, ITransactionRequest;

    public sealed class DefinirPrazoLimpezaHandler(
        IAcessoAplicacaoQuery acesso,
        IAutorizacaoAplicacao autorizacao,
        IAplicacaoRepositorio repositorio,
        IUnitOfWork uow,
        IAuditoria auditoria) : IRequestHandler<DefinirPrazoLimpezaCommand, Result<PrazoLimpezaDto>>
    {
        public static readonly Erro Conflito = new("aplicacao.conflito", "Outra alteração foi gravada ao mesmo tempo nesta Aplicação; recarregue e tente de novo.", TipoErro.Conflict);

        public async Task<Result<PrazoLimpezaDto>> Handle(DefinirPrazoLimpezaCommand request, CancellationToken cancellationToken)
        {
            var id = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (id is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var autorizado = await autorizacao.AutorizarAsync(id.Value, OperacaoAplicacao.EditarTetoCusto, cancellationToken);
            if (!autorizado.IsSuccess)
                return Result<PrazoLimpezaDto>.Falha(autorizado.Errors.ToArray());

            var aplicacao = await repositorio.ObterAsync(id.Value, cancellationToken);
            if (aplicacao is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var antes = Estado(aplicacao);
            var definido = aplicacao.DefinirPrazoLimpeza(request.PrazoDias);
            if (!definido.IsSuccess)
                return Result<PrazoLimpezaDto>.Falha(definido.Errors.ToArray());

            auditoria.Registrar("Aplicacao", aplicacao.PublicId, AcaoAuditoria.Alterou, antes, Estado(aplicacao), new DadosDoRegistro(aplicacao.Id, CategoriaAuditoria.Cadastro));

            try
            {
                await uow.SaveChangesAsync();
            }
            catch (ConcorrenciaOtimistaException)
            {
                // Perdeu a corrida: o que o vencedor gravou decide. Mesmo valor = idempotente; outro = 409.
                var gravado = await repositorio.ObterPrazoLimpezaGravadoAsync(id.Value, cancellationToken);
                var pedido = request.PrazoDias ?? AplicacaoEntity.PrazoLimpezaPadraoDias;
                return gravado == pedido
                    ? Result<PrazoLimpezaDto>.Sucesso(new PrazoLimpezaDto { PrazoDias = gravado })
                    : Result<PrazoLimpezaDto>.Falha(Conflito);
            }

            return Result<PrazoLimpezaDto>.Sucesso(new PrazoLimpezaDto { PrazoDias = aplicacao.PrazoLimpezaDias });
        }

        private static object Estado(AplicacaoEntity a) => new { a.PrazoLimpezaDias };
    }
}
