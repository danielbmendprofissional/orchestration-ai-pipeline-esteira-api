using Esteira.Application.Aplicacoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Excecoes;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Excecoes
{
    // `motivo` ≥ 10 em reprovar, revogar e na autoaprovação (a regra mora no domínio). Texto puro, nunca no log.
    public sealed record AprovarExcecaoCommand(Guid Id, string? Motivo) : IRequest<Result<ExcecaoDetalheDto>>;

    public sealed record ReprovarExcecaoCommand(Guid Id, string? Motivo) : IRequest<Result<ExcecaoDetalheDto>>;

    public sealed record RevogarExcecaoCommand(Guid Id, string? Motivo) : IRequest<Result<ExcecaoDetalheDto>>;

    public sealed record CancelarExcecaoCommand(Guid Id) : IRequest<Result<ExcecaoDetalheDto>>;

    public sealed record ExcluirExcecaoCommand(Guid Id, string? Motivo) : IRequest<Result<ExcecaoDetalheDto>>;

    // Aprovar, reprovar, revogar, cancelar e excluir (spec 04-excecoes.md). A autorização parte da Aplicação do REGISTRO, nunca do corpo:
    // inexistente e sem papel respondem o mesmo 404; papel sem a ação, 403. Auditoria na mesma transação (um SaveChanges).
    public sealed class DecidirExcecaoHandler(
        IExcecaoRepositorio repositorio, IExcecaoQuery query, IAutorizacaoAplicacao autorizacao, IUnitOfWork uow,
        IAuditoria auditoria, IUsuarioAtual usuario, TimeProvider relogio, IReavaliadorDeEtapas reavaliador,
        ILogger<DecidirExcecaoHandler>? log = null) :
        IRequestHandler<AprovarExcecaoCommand, Result<ExcecaoDetalheDto>>,
        IRequestHandler<ReprovarExcecaoCommand, Result<ExcecaoDetalheDto>>,
        IRequestHandler<RevogarExcecaoCommand, Result<ExcecaoDetalheDto>>,
        IRequestHandler<CancelarExcecaoCommand, Result<ExcecaoDetalheDto>>,
        IRequestHandler<ExcluirExcecaoCommand, Result<ExcecaoDetalheDto>>
    {
        public Task<Result<ExcecaoDetalheDto>> Handle(AprovarExcecaoCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.Id, OperacaoAplicacao.DecidirExcecao, "aprovou a Exceção",
                (e, pessoa, acesso, em) => e.Aprovar(pessoa, acesso.EhMor, request.Motivo, em), request.Motivo, reavaliar: true, cancellationToken);

        public Task<Result<ExcecaoDetalheDto>> Handle(ReprovarExcecaoCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.Id, OperacaoAplicacao.DecidirExcecao, "reprovou a Exceção",
                (e, pessoa, _, em) => e.Reprovar(pessoa, request.Motivo ?? string.Empty, em), request.Motivo, reavaliar: false, cancellationToken);

        public Task<Result<ExcecaoDetalheDto>> Handle(RevogarExcecaoCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.Id, OperacaoAplicacao.DecidirExcecao, "revogou a Exceção",
                (e, pessoa, _, em) => e.Revogar(pessoa, request.Motivo ?? string.Empty, em), request.Motivo, reavaliar: false, cancellationToken);

        public Task<Result<ExcecaoDetalheDto>> Handle(ExcluirExcecaoCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.Id, OperacaoAplicacao.DecidirExcecao, "excluiu a Exceção",
                (e, pessoa, _, em) => e.Excluir(pessoa, request.Motivo ?? string.Empty, em), request.Motivo, reavaliar: false, cancellationToken);

        // Cancelar vale a quem pediu (qualquer papel na Aplicação); o domínio recusa quem não pediu.
        public Task<Result<ExcecaoDetalheDto>> Handle(CancelarExcecaoCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.Id, OperacaoAplicacao.PedirExcecao, "cancelou o pedido de Exceção",
                (e, pessoa, _, em) => e.Cancelar(pessoa, em), null, reavaliar: false, cancellationToken);

        private async Task<Result<ExcecaoDetalheDto>> ExecutarAsync(
            Guid id, OperacaoAplicacao operacao, string verbo, Func<ExcecaoEntity, PessoaDaExcecao, AcessoAplicacao, DateTime, Result> transicao,
            string? motivo, bool reavaliar, CancellationToken ct)
        {
            var excecao = await repositorio.ObterAsync(id, ct);
            if (excecao is null)
                return ExcecaoErros.NaoEncontrada;

            var acesso = await autorizacao.ObterAcessoAsync(excecao.AplicacaoId, ct);
            if (!acesso.EhMor && !acesso.TemPapel)
                return ExcecaoErros.NaoEncontrada;
            if (!acesso.Pode(operacao))
                return ExcecaoErros.SemPermissao;

            var em = relogio.GetUtcNow().UtcDateTime;
            var antes = PedirExcecaoHandler.Estado(excecao);
            var feito = transicao(excecao, new PessoaDaExcecao(usuario.Id, usuario.Nome), acesso, em);
            if (!feito.IsSuccess)
                return Result<ExcecaoDetalheDto>.Falha(feito.Errors.Select(Como422).ToArray());

            auditoria.Registrar("Excecao", excecao.PublicId, AcaoAuditoria.Alterou, antes, PedirExcecaoHandler.Estado(excecao),
                new DadosDoRegistro(excecao.AplicacaoId, CategoriaAuditoria.Excecao, Verbo: verbo, ObjetoCodigo: excecao.ChaveDoTipo,
                    Motivo: string.IsNullOrWhiteSpace(motivo) ? null : motivo, Autoaprovacao: excecao.Autoaprovacao));

            try
            {
                await uow.SaveChangesAsync();
            }
            catch (ConcorrenciaOtimistaException)
            {
                // Perdeu a corrida: outra decisão venceu na mesma Exceção. Decisão não é idempotente (autor e motivo diferem): 409.
                return ExcecaoErros.EstadoInvalido;
            }

            // Só aprovar libera Etapa. Falha da reavaliação nunca desfaz a decisão já gravada (log só com ids).
            if (reavaliar)
            {
                try
                {
                    await reavaliador.ReavaliarAsync(excecao.AplicacaoId, excecao.Ambientes, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log?.LogWarning(ex, "Exceção {ExcecaoId} aprovada, mas a reavaliação das Etapas falhou", excecao.PublicId);
                }
            }

            var detalhe = await query.ObterAsync(excecao.PublicId, DateOnly.FromDateTime(em), ct);
            return detalhe is null ? ExcecaoErros.NaoEncontrada : Result<ExcecaoDetalheDto>.Sucesso(detalhe);
        }

        private static Erro Como422(Erro erro)
            => erro.Code == "excecao.corpo-invalido" ? ExcecaoErros.CorpoInvalido(erro.Message) : erro;
    }
}
