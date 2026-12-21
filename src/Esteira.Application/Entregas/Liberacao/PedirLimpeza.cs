using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;

namespace Esteira.Application.Entregas.Liberacao
{
    public sealed record PedirLimpezaCommand(Guid AplicacaoId, string? CodigoFatia) : IRequest<Result<FatiaExcluidaDto>>;

    // E8.3: "Pedir a limpeza de novo". Mesmo papel do Excluir; com E8 desligada responde 404 como Aplicação inexistente. Idempotente: com número
    // já gravado devolve a issue existente; sem número procura a issue aberta pelo título antes de criar. Reenvio × reenvio: a gravação do
    // perdedor bate no token da linha; recarrega e devolve o número do vencedor.
    public sealed class PedirLimpezaHandler(
        IAutorizacaoAplicacao autorizacao, IAcessoAplicacaoQuery acesso, IFatiaExcluidaRepositorio exclusoes, IPedidoDeLimpeza limpeza,
        IPainelAplicacaoQuery apps, IPainelDeFatias painel, IUsuarioAtual usuario, IUnitOfWork uow, IAuditoria auditoria, IOpcoesDaEntrega opcoes,
        ILiberacaoRepositorio? liberacoes = null)
        : IRequestHandler<PedirLimpezaCommand, Result<FatiaExcluidaDto>>
    {
        public static readonly Erro NaoEncontrada = new(
            "exclusao.nao-encontrada", "Esta Fatia não foi excluída enquanto Pronta para Entrega.", TipoErro.NotFound);

        public async Task<Result<FatiaExcluidaDto>> Handle(PedirLimpezaCommand request, CancellationToken cancellationToken)
        {
            if (!opcoes.E8Ligada)
                return AutorizacaoAplicacao.NaoEncontrada;

            var aplicacaoId = await acesso.ResolverIdAsync(request.AplicacaoId, cancellationToken);
            if (aplicacaoId is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(aplicacaoId.Value, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return AutorizacaoAplicacao.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.ExcluirFatia))
                return AutorizacaoAplicacao.PapelInsuficiente;

            var codigo = (request.CodigoFatia ?? string.Empty).Trim().ToUpperInvariant();
            // E8b.2: a FatiaExcluida (Pronta excluída) tem precedência; senão, com E8b, a Liberação em `excluida` (aguardando excluída).
            var linha = await exclusoes.ObterAsync(aplicacaoId.Value, codigo, cancellationToken);
            LiberacaoDaFatiaEntity? lib = null;
            if (linha is null && opcoes.E8bLigada && liberacoes is not null)
            {
                lib = await liberacoes.ObterAsync(aplicacaoId.Value, codigo, cancellationToken);
                if (lib?.Estado != EstadoLiberacao.Excluida)
                    lib = null;
            }

            if (linha is null && lib is null)
                return NaoEncontrada;

            var app = (await apps.ListarVisiveisAsync(usuario.Id, usuario.EhMor, cancellationToken)).FirstOrDefault(a => a.Id == request.AplicacaoId);
            if (app is null)
                return AutorizacaoAplicacao.NaoEncontrada;

            var semFlag = linha?.SemFlag ?? false;
            var motivo = linha is not null ? linha.MotivoExclusao : lib!.MotivoExclusao ?? string.Empty;
            var excluidaPor = linha is not null ? linha.ExcluidaPorNome : lib!.ExcluidaPorNome ?? string.Empty;
            var numeroGravado = linha is not null ? linha.IssueDeLimpezaNumero : lib!.IssueDeLimpezaNumero;

            if (numeroGravado is { } existente)
                return Resposta(codigo, semFlag, DestinoDaLimpeza.De(app, null), existente);

            // Links são de cortesia: o instantâneo do Painel pode não ter mais a Fatia ou estar fora; a issue sai sem eles.
            var lido = await painel.ObterAsync(app.Entrada, cancellationToken);
            var fatia = lido.Situacao == SituacaoDoPainel.Ok
                ? lido.Fatias.FirstOrDefault(f => string.Equals(f.Codigo, codigo, StringComparison.OrdinalIgnoreCase))
                : null;
            var destino = DestinoDaLimpeza.De(app, fatia);
            if (destino is null)
                return Fatias.Consultas.PainelErros.SemWorkspace;

            var pedido = await limpeza.PedirAsync(destino, codigo, motivo, excluidaPor, cancellationToken);
            if (!pedido.IsSuccess)
                return Result<FatiaExcluidaDto>.Falha([.. pedido.Errors]);

            await uow.BeginTransactionAsync();
            try
            {
                var registrado = linha is not null
                    ? linha.RegistrarIssueDeLimpeza(pedido.Value)
                    : lib!.RegistrarIssueDeLimpeza(pedido.Value);
                if (!registrado.IsSuccess)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    return Result<FatiaExcluidaDto>.Falha([.. registrado.Errors]);
                }
                auditoria.Registrar(linha is not null ? "FatiaExcluida" : "LiberacaoDaFatia", linha?.PublicId ?? lib!.PublicId, AcaoAuditoria.Alterou, null,
                    new { fatia = codigo, issueDeLimpeza = pedido.Value },
                    new DadosDoRegistro(aplicacaoId.Value, CategoriaAuditoria.Liberacao, UsuarioNome: usuario.Nome,
                        Verbo: "pediu a limpeza da Fatia", ObjetoCodigo: codigo));
                await uow.SaveChangesAsync();
                await uow.CommitAsync();
                return Resposta(codigo, semFlag, destino, pedido.Value);
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                await uow.RollbackAsync();
                uow.DescartarRastreamento();

                // Outro reenvio gravou antes: o vencedor decide (mesmo número ou o dele; nunca 500).
                var numero = linha is not null
                    ? (await exclusoes.ObterAsync(aplicacaoId.Value, codigo, cancellationToken))?.IssueDeLimpezaNumero
                    : (await liberacoes!.ObterAsync(aplicacaoId.Value, codigo, cancellationToken))?.IssueDeLimpezaNumero;
                return numero is { } n
                    ? Resposta(codigo, semFlag, destino, n)
                    : ExclusaoErros.Conflito;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }
        }

        private static Result<FatiaExcluidaDto> Resposta(string codigo, bool semFlag, DestinoDaLimpeza? destino, long numero)
            => Result<FatiaExcluidaDto>.Sucesso(new(codigo, "excluida", semFlag, destino?.Issue(numero) ?? new IssueDeLimpezaDto(numero, null)));
    }
}
