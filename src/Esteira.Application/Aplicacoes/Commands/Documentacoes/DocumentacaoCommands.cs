using Esteira.Application.Common.Extensions;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.Transaction;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using FluentValidation;
using MediatR;

namespace Esteira.Application.Aplicacoes.Commands.Documentacoes
{
    public sealed record CriarDocumentacaoCommand(Guid ProjetoId, string Ambiente, string Origem, string? Endereco)
        : IRequest<Result<DocumentacaoDto>>, ITransactionRequest;

    // Projeto e Ambiente não mudam: para mudar, exclua e cadastre outra.
    public sealed record AlterarDocumentacaoCommand(Guid ProjetoId, Guid DocumentacaoId, string Origem, string? Endereco)
        : IRequest<Result<DocumentacaoDto>>, ITransactionRequest;

    public sealed record RemoverDocumentacaoCommand(Guid ProjetoId, Guid DocumentacaoId) : IRequest<Result>, ITransactionRequest;

    internal static class DocumentacaoRegras
    {
        public static IRuleBuilderOptions<T, string> OrigemValida<T>(this IRuleBuilder<T, string> regra)
            => regra.Must(o => EnumKebab.TentarLer<OrigemDaDocumentacao>(o, out _))
                .WithErrorCode("documentacao.origem-invalida")
                .WithMessage("Origem inválida. Use padrao ou outro.");

        public static object Estado(ProjetoEntity projeto, DocumentacaoEntity d) => new
        {
            Projeto = projeto.PublicId,
            Ambiente = EnumKebab.Texto(d.Ambiente),
            Origem = EnumKebab.Texto(d.Origem),
            d.Endereco
        };
    }

    public sealed class CriarDocumentacaoValidator : AbstractValidator<CriarDocumentacaoCommand>
    {
        public CriarDocumentacaoValidator()
        {
            RuleFor(x => x.Ambiente).Must(a => EnumKebab.TentarLer<AmbienteDeploy>(a, out _))
                .WithErrorCode("ambiente.invalido").WithMessage("Ambiente inválido. Use qa, hml ou producao.");
            RuleFor(x => x.Origem).OrigemValida();
        }
    }

    public sealed class AlterarDocumentacaoValidator : AbstractValidator<AlterarDocumentacaoCommand>
    {
        public AlterarDocumentacaoValidator() => RuleFor(x => x.Origem).OrigemValida();
    }

    public sealed class CriarDocumentacaoHandler(
        IAutorizacaoAplicacao autorizacao, IProjetoRepositorio projetos, IUnitOfWork uow, IAuditoria auditoria, IUrlDaDocumentacao? url = null)
        : IRequestHandler<CriarDocumentacaoCommand, Result<DocumentacaoDto>>
    {
        public async Task<Result<DocumentacaoDto>> Handle(CriarDocumentacaoCommand request, CancellationToken cancellationToken)
        {
            var carregado = await ProjetoErros.CarregarAutorizadoAsync(projetos, autorizacao, request.ProjetoId, cancellationToken);
            if (!carregado.IsSuccess)
                return Result<DocumentacaoDto>.Falha(carregado.Errors.ToArray());

            var projeto = carregado.Value;
            EnumKebab.TentarLer<AmbienteDeploy>(request.Ambiente, out var ambiente);
            EnumKebab.TentarLer<OrigemDaDocumentacao>(request.Origem, out var origem);

            var linha = await projetos.ObterAmbienteAsync(projeto.Id, ambiente, cancellationToken);
            if (linha is null)
                return ProjetoErros.AmbienteNaoEncontrado;
            if (!linha.Habilitado)
                return ProjetoErros.AmbienteDesabilitadoParaDocumentacao;

            if (origem == OrigemDaDocumentacao.Padrao && Documentacao.Padrao(url, projeto, ambiente) is null)
                return ProjetoErros.DocumentacaoSemPadrao;

            var criada = DocumentacaoEntity.Criar(projeto.Id, projeto.Stack, ambiente, origem, request.Endereco);
            if (!criada.IsSuccess)
                return Result<DocumentacaoDto>.Falha(criada.Errors.ToArray());

            var documentacao = criada.Value;
            if (await projetos.DocumentacaoExisteAsync(projeto.Id, ambiente, cancellationToken))
                return ProjetoErros.DocumentacaoDuplicada;

            await projetos.AdicionarDocumentacaoAsync(documentacao, cancellationToken);
            auditoria.Registrar("Documentacao", documentacao.PublicId, AcaoAuditoria.Criou, null, DocumentacaoRegras.Estado(projeto, documentacao),
                new DadosDoRegistro(projeto.AplicacaoId, CategoriaAuditoria.Cadastro));

            try
            {
                await uow.SaveChangesAsync();
            }
            catch (ViolacaoDeUnicidadeException violacao) when (ProjetoErros.DaViolacao(violacao) is not null)
            {
                return Result<DocumentacaoDto>.Falha(ProjetoErros.DaViolacao(violacao)!);
            }

            return Result<DocumentacaoDto>.Sucesso(Documentacao.Dto(url, projeto, documentacao));
        }
    }

    public sealed class AlterarDocumentacaoHandler(
        IAutorizacaoAplicacao autorizacao, IProjetoRepositorio projetos, IUnitOfWork uow, IAuditoria auditoria, IUrlDaDocumentacao? url = null)
        : IRequestHandler<AlterarDocumentacaoCommand, Result<DocumentacaoDto>>
    {
        public async Task<Result<DocumentacaoDto>> Handle(AlterarDocumentacaoCommand request, CancellationToken cancellationToken)
        {
            var carregado = await ProjetoErros.CarregarAutorizadoAsync(projetos, autorizacao, request.ProjetoId, cancellationToken);
            if (!carregado.IsSuccess)
                return Result<DocumentacaoDto>.Falha(carregado.Errors.ToArray());

            var projeto = carregado.Value;
            var documentacao = await projetos.ObterDocumentacaoAsync(projeto.Id, request.DocumentacaoId, cancellationToken);
            if (documentacao is null)
                return ProjetoErros.DocumentacaoNaoEncontrada;

            EnumKebab.TentarLer<OrigemDaDocumentacao>(request.Origem, out var origem);
            if (origem == OrigemDaDocumentacao.Padrao && Documentacao.Padrao(url, projeto, documentacao.Ambiente) is null && projeto.Stack == Stack.Dotnet)
                return ProjetoErros.DocumentacaoSemPadrao;

            var antes = DocumentacaoRegras.Estado(projeto, documentacao);
            var alterada = documentacao.Alterar(projeto.Stack, origem, request.Endereco);
            if (!alterada.IsSuccess)
                return Result<DocumentacaoDto>.Falha(alterada.Errors.ToArray());

            auditoria.Registrar("Documentacao", documentacao.PublicId, AcaoAuditoria.Alterou, antes, DocumentacaoRegras.Estado(projeto, documentacao),
                new DadosDoRegistro(projeto.AplicacaoId, CategoriaAuditoria.Cadastro));
            await uow.SaveChangesAsync();

            return Result<DocumentacaoDto>.Sucesso(Documentacao.Dto(url, projeto, documentacao));
        }
    }

    public sealed class RemoverDocumentacaoHandler(IAutorizacaoAplicacao autorizacao, IProjetoRepositorio projetos, IAuditoria auditoria)
        : IRequestHandler<RemoverDocumentacaoCommand, Result>
    {
        public async Task<Result> Handle(RemoverDocumentacaoCommand request, CancellationToken cancellationToken)
        {
            var carregado = await ProjetoErros.CarregarAutorizadoAsync(projetos, autorizacao, request.ProjetoId, cancellationToken);
            if (!carregado.IsSuccess)
                return Result.Falha(carregado.Errors.ToArray());

            var projeto = carregado.Value;
            var documentacao = await projetos.ObterDocumentacaoAsync(projeto.Id, request.DocumentacaoId, cancellationToken);
            if (documentacao is null)
                return Result.Falha(ProjetoErros.DocumentacaoNaoEncontrada);

            auditoria.Registrar("Documentacao", documentacao.PublicId, AcaoAuditoria.Removeu, DocumentacaoRegras.Estado(projeto, documentacao), null,
                new DadosDoRegistro(projeto.AplicacaoId, CategoriaAuditoria.Cadastro));
            projetos.RemoverDocumentacao(documentacao);
            return Result.Sucesso();
        }
    }
}
