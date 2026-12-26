using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using MediatR;

namespace Esteira.Application.Entregas.Backups
{
    // X4.2 (spec 19-backups-pre-publicacao.md). `Projeto` é o nome do Projeto do Fluxo; `Versao` nula quando o Fluxo não tem número.
    // O `local` do arquivo não é devolvido. `Nome` é texto de terceiro: nunca em log.
    public sealed record BackupDaEntregaDto(
        string Nome, string Projeto,
        [property: System.Text.Json.Serialization.JsonRequired] string? Versao,
        DateTime FeitoEm);

    public interface IBackupsQuery
    {
        // Aplicação da Entrega (id público); nulo se a Entrega não existe.
        Task<long?> ObterAplicacaoAsync(Guid entregaPublicId, CancellationToken cancellationToken = default);

        // Os mais recentes da Aplicação, do mais novo ao mais antigo.
        Task<IReadOnlyList<BackupDaEntregaDto>> RecentesAsync(long aplicacaoId, int quantos, CancellationToken cancellationToken = default);
    }

    public sealed record ListarBackupsQuery(Guid EntregaId) : IRequest<Result<IReadOnlyList<BackupDaEntregaDto>>>;

    // Acesso igual ao das Análises: qualquer papel na Aplicação (ou MOR); Entrega inexistente e sem acesso respondem o mesmo 404.
    public sealed class ListarBackupsHandler(IBackupsQuery query, IAutorizacaoAplicacao autorizacao)
        : IRequestHandler<ListarBackupsQuery, Result<IReadOnlyList<BackupDaEntregaDto>>>
    {
        public const int Quantos = 3;

        public async Task<Result<IReadOnlyList<BackupDaEntregaDto>>> Handle(ListarBackupsQuery request, CancellationToken cancellationToken)
        {
            var aplicacaoId = await query.ObterAplicacaoAsync(request.EntregaId, cancellationToken);
            if (aplicacaoId is null)
                return EntregaErros.NaoEncontrada;

            var acesso = await autorizacao.ObterAcessoAsync(aplicacaoId.Value, cancellationToken);
            if (!acesso.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;

            return Result<IReadOnlyList<BackupDaEntregaDto>>.Sucesso(await query.RecentesAsync(aplicacaoId.Value, Quantos, cancellationToken));
        }
    }
}
