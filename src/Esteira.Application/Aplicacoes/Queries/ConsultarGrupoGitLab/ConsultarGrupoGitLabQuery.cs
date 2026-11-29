using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using FluentValidation;
using MediatR;

namespace Esteira.Application.Aplicacoes.Queries.ConsultarGrupoGitLab
{
    // A1b: a gaveta "Nova aplicação" mostra o grupo encontrado antes de criar. Só lê: não grava nem audita.
    public sealed record ConsultarGrupoGitLabQuery(string Caminho) : IRequest<Result<GrupoGitLabConsultadoDto>>;

    public sealed record GrupoGitLabConsultadoDto(string Caminho, string Nome, bool JaVinculado);

    public sealed class ConsultarGrupoGitLabValidator : AbstractValidator<ConsultarGrupoGitLabQuery>
    {
        public ConsultarGrupoGitLabValidator()
        {
            RuleFor(x => x.Caminho).NotEmpty().WithErrorCode("aplicacao.grupo-obrigatorio").WithMessage("Informe o grupo do GitLab.");
            RuleFor(x => x.Caminho).MaximumLength(AplicacaoEntity.MaxGrupoGitLabCaminho).WithErrorCode("aplicacao.grupo-grande")
                .WithMessage($"O grupo do GitLab aceita até {AplicacaoEntity.MaxGrupoGitLabCaminho} caracteres.");
        }
    }

    public sealed class ConsultarGrupoGitLabHandler(IAutorizacaoAplicacao autorizacao, IGitLab gitlab, IAplicacaoRepositorio repositorio)
        : IRequestHandler<ConsultarGrupoGitLabQuery, Result<GrupoGitLabConsultadoDto>>
    {
        public async Task<Result<GrupoGitLabConsultadoDto>> Handle(ConsultarGrupoGitLabQuery request, CancellationToken cancellationToken)
        {
            if (!autorizacao.PodeCriar())
                return Result<GrupoGitLabConsultadoDto>.Falha(AutorizacaoAplicacao.PapelInsuficiente);

            var grupo = await gitlab.ObterGrupoAsync(request.Caminho.Trim(), cancellationToken);
            if (!grupo.IsSuccess)
                return Result<GrupoGitLabConsultadoDto>.Falha(grupo.Errors.ToArray());

            var vinculado = await repositorio.GrupoVinculadoAsync(grupo.Value.Id, cancellationToken);

            return Result<GrupoGitLabConsultadoDto>.Sucesso(new GrupoGitLabConsultadoDto(grupo.Value.Caminho, grupo.Value.Nome, vinculado));
        }
    }
}
