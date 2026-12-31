using Esteira.Application.Common.Extensions;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Transaction;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using FluentValidation;
using MediatR;

namespace Esteira.Application.Aplicacoes.Commands.AlterarScan
{
    public sealed record AlterarScanCommand(Guid ProjetoId, string Scan) : IRequest<Result<ProjetoResumoDto>>, ITransactionRequest;

    public sealed class AlterarScanValidator : AbstractValidator<AlterarScanCommand>
    {
        public AlterarScanValidator() => RuleFor(x => x.Scan).Must(s => EnumKebab.TentarLer<ScanDast>(s, out _))
            .WithErrorCode("projeto.scan-invalido").WithMessage("Scan inválido. Use completo, superficial ou desligado.");
    }

    // É decisão de segurança: quem muda é quem edita a Política, não quem edita o cadastro.
    public sealed class AlterarScanHandler(
        IAutorizacaoAplicacao autorizacao, IProjetoRepositorio projetos, IAuditoria auditoria)
        : IRequestHandler<AlterarScanCommand, Result<ProjetoResumoDto>>
    {
        public async Task<Result<ProjetoResumoDto>> Handle(AlterarScanCommand request, CancellationToken cancellationToken)
        {
            var projeto = await projetos.ObterPorPublicIdAsync(request.ProjetoId, cancellationToken);
            if (projeto is null)
                return ProjetoErros.NaoEncontrado;

            var autorizado = await autorizacao.AutorizarAsync(projeto.AplicacaoId, OperacaoAplicacao.EditarPolitica, cancellationToken);
            if (!autorizado.IsSuccess)
                return Result<ProjetoResumoDto>.Falha(autorizado.Errors.ToArray());

            // Os repositórios da própria Esteira não consultam a Esteira: a escolha deles fica no .gitlab-ci.yml.
            if (projeto.DaPropriaEsteira)
                return ProjetoErros.ScanDaPropriaEsteira;

            EnumKebab.TentarLer<ScanDast>(request.Scan, out var scan);
            if (projeto.Scan != scan)
            {
                var antes = new { Projeto = projeto.PublicId, Scan = EnumKebab.Texto(projeto.Scan) };
                projeto.AlterarScan(scan);
                auditoria.Registrar("ScanDast", projeto.PublicId, AcaoAuditoria.Alterou, antes, new { Projeto = projeto.PublicId, Scan = EnumKebab.Texto(scan) },
                    new DadosDoRegistro(projeto.AplicacaoId, CategoriaAuditoria.Politica));
            }

            return Result<ProjetoResumoDto>.Sucesso(await projetos.MontarDtoAsync(projeto, cancellationToken));
        }
    }
}
