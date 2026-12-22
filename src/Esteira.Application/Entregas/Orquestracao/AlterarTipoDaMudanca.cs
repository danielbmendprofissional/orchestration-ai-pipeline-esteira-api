using Esteira.Application.Aplicacoes;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Orquestracao
{
    // E4b: corrige o tipo da mudança (minor|major) antes de confirmar a produção. Só Publicador ou MOR; `Tipo` fora do enum -> 400.
    public sealed record AlterarTipoDaMudancaCommand(Guid EntregaId, Guid FluxoId, string? Tipo) : IRequest<Result>;

    // Autorização parte da Aplicação da Entrega do registro: inexistente e sem papel respondem o mesmo 404; papel sem a ação, 403.
    // A regra de travamento mora no Fluxo; o token de concorrência do Fluxo/Etapa decide a corrida com o Confirmar.
    public sealed class AlterarTipoDaMudancaHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas,
        IUnitOfWork uow, IAuditoria auditoria, IUsuarioAtual usuario) : IRequestHandler<AlterarTipoDaMudancaCommand, Result>
    {
        private static readonly Erro TipoInvalido = new(
            "fluxo.tipo-invalido", "O tipo da mudança deve ser minor ou major.", TipoErro.Validation);

        private static readonly Erro TipoTravado = new(
            "fluxo.tipo-travado", "O tipo da mudança não pode mais ser alterado.", TipoErro.Conflict);

        public async Task<Result> Handle(AlterarTipoDaMudancaCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            if (entrega is null || fluxo is null)
                return Result.Falha(EntregaErros.NaoEncontrada);

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return Result.Falha(EntregaErros.NaoEncontrada);
            if (!permissao.Pode(OperacaoAplicacao.AlterarTipoDaMudanca))
                return Result.Falha(AprovacaoErros.SemPermissao);

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
            if (pessoa is null)
                return Result.Falha(DecisaoErros.PessoaNaoRegistrada);

            // Só os nomes do enum; número ("1") não vale.
            var texto = request.Tipo?.Trim();
            if (string.IsNullOrEmpty(texto) || char.IsDigit(texto[0]) || !Enum.TryParse<TipoMudanca>(texto, ignoreCase: true, out var tipo)
                || !Enum.IsDefined(tipo) || tipo == TipoMudanca.Patch || !Enum.GetNames<TipoMudanca>().Contains(texto, StringComparer.OrdinalIgnoreCase))
                return Result.Falha(TipoInvalido);

            if (!RegrasDaVersao.EntregaAberta(entrega))
                return Result.Falha(TipoTravado);

            // Fluxo travado recusa também o mesmo tipo: a resposta tem de bater com `podeAlterarTipo`.
            if (fluxo.TipoTravado)
                return Result.Falha(TipoTravado);

            var antes = fluxo.TipoMudanca;
            if (antes == tipo)
                return Result.Sucesso();

            await uow.BeginTransactionAsync();
            try
            {
                var feito = fluxo.AlterarTipoDaMudanca(tipo);
                if (feito.IsSuccess)
                    entregas.TocarEtapa(fluxo.Etapa(EtapaDoFluxo.Prd)); // o Confirmar grava esta Etapa: o token dela decide a corrida
                if (!feito.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return feito;
                }

                auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou,
                    new { tipoDaMudanca = antes.ToString().ToLowerInvariant() }, new { tipoDaMudanca = tipo.ToString().ToLowerInvariant() },
                    new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Entrega, UsuarioNome: pessoa.Nome,
                        Verbo: "Alterou o tipo da mudança", ObjetoCodigo: fluxo.PublicId.ToString()));

                await uow.SaveChangesAsync();
                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Confirmar (mesma Etapa prd) ou outra alteração gravou antes: o vencedor prevalece e o tipo já não pode ser trocado.
                await uow.RollbackAsync();
                return Result.Falha(TipoTravado);
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            return Result.Sucesso();
        }
    }
}
