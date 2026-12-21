using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Domain.Aplicacoes;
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
    public sealed record FatiaExcluidaDto(string CodigoFatia, string Estado, bool? SemFlag = null, IssueDeLimpezaDto? IssueDeLimpeza = null);

    // E7b.4: Excluir a Fatia aguardando liberação. A autorização parte da Aplicação da rota: inexistente e sem papel respondem o mesmo 404; papel sem
    // a ação (Aprovador de negócio ou MOR), 403. Uma única transação; a corrida (token da Liberação, índice único) vira 409, nunca 500.
    public sealed class ExcluirFatiaHandler(
        IAutorizacaoAplicacao autorizacao, IPessoaRepositorio pessoas, IControleDeFlags controle, IUnitOfWork uow, IUsuarioAtual usuario,
        IAcessoAplicacaoQuery acesso, IPublicadorDeEventos eventos, ILiberacaoRepositorio liberacoes, ILogger<ExcluirFatiaHandler>? log = null, IOpcoesDaEntrega? opcoes = null, IFatiaProntaParaExcluir? pronta = null,
        IFatiaExcluidaRepositorio? exclusoes = null, IPedidoDeLimpeza? limpeza = null, IAuditoria? auditoria = null,
        IPainelAplicacaoQuery? apps = null, IPainelDeFatias? painel = null)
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
                return Result<FatiaExcluidaDto>.Sucesso(new FatiaExcluidaDto(lida.Codigo, "excluida", lida.SemFlag,
                    await PedirLimpezaAsync(lida, usuario.Nome, aplicacaoId.Value, cancellationToken)));

            var liberacao = await liberacoes.ObterAsync(aplicacaoId.Value, codigo, cancellationToken);
            await PublicarAsync(request.AplicacaoId, liberacao, codigo, cancellationToken);
            var issueAguardando = opcoes?.E8bLigada == true && liberacao is { Estado: EstadoLiberacao.Excluida }
                ? await PedirLimpezaDaLiberacaoAsync(liberacao, request.AplicacaoId, aplicacaoId.Value, cancellationToken)
                : null;
            return Result<FatiaExcluidaDto>.Sucesso(new FatiaExcluidaDto(codigo, EnumKebab.Texto(liberacao?.Estado ?? EstadoLiberacao.Excluida), IssueDeLimpeza: issueAguardando));
        }

        // E8b.2: o mesmo desenho do ramo da Pronta para a Fatia aguardando excluída. Depois do commit, fora da transação; falha do GitLab
        // nunca desfaz a exclusão (nulo; o reenvio procura a issue pelo título). Os links vêm do instantâneo do Painel, de cortesia.
        private async Task<IssueDeLimpezaDto?> PedirLimpezaDaLiberacaoAsync(LiberacaoDaFatiaEntity liberacao, Guid aplicacaoPublica, long aplicacaoId, CancellationToken ct)
        {
            if (limpeza is null || apps is null || painel is null)
                return null;

            try
            {
                var app = (await apps.ListarVisiveisAsync(usuario.Id, usuario.EhMor, ct)).FirstOrDefault(a => a.Id == aplicacaoPublica);
                if (app is null)
                    return null;

                var lido = await painel.ObterAsync(app.Entrada, ct);
                var fatia = lido.Situacao == SituacaoDoPainel.Ok
                    ? lido.Fatias.FirstOrDefault(f => string.Equals(f.Codigo, liberacao.CodigoFatia, StringComparison.OrdinalIgnoreCase))
                    : null;
                var destino = DestinoDaLimpeza.De(app, fatia);
                if (destino is null)
                    return null;

                var pedido = await limpeza.PedirAsync(destino, liberacao.CodigoFatia, liberacao.MotivoExclusao ?? string.Empty, usuario.Nome, ct);
                if (!pedido.IsSuccess)
                {
                    log?.LogWarning("A exclusão da Fatia {Fatia} foi gravada, mas a issue de limpeza não: {Erro}", liberacao.CodigoFatia, pedido.Errors[0].Code);
                    return null;
                }

                var issue = destino.Issue(pedido.Value);
                try
                {
                    await uow.BeginTransactionAsync();
                    var registrado = liberacao.RegistrarIssueDeLimpeza(pedido.Value);
                    if (!registrado.IsSuccess)
                        throw new InvalidOperationException(registrado.Errors[0].Code);
                    auditoria?.Registrar("LiberacaoDaFatia", liberacao.PublicId, AcaoAuditoria.Alterou, null, new { fatia = liberacao.CodigoFatia, issueDeLimpeza = pedido.Value },
                        new DadosDoRegistro(aplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: usuario.Nome,
                            Verbo: "pediu a limpeza da Fatia", ObjetoCodigo: liberacao.CodigoFatia));
                    await uow.SaveChangesAsync();
                    await uow.CommitAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    log?.LogWarning(ex, "A issue de limpeza #{Numero} da Fatia {Fatia} foi criada, mas o número não foi gravado", pedido.Value, liberacao.CodigoFatia);
                }

                return issue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "A exclusão da Fatia {Fatia} foi gravada, mas o pedido da issue de limpeza falhou", liberacao.CodigoFatia);
                return null;
            }
        }

        // E8.3: depois do commit da exclusão, fora da transação. Falha do GitLab nunca desfaz a exclusão: devolve nulo (o reenvio procura a issue
        // pelo título). Se a issue existe mas o número não foi gravado, devolve o número mesmo assim.
        private async Task<IssueDeLimpezaDto?> PedirLimpezaAsync(FatiaProntaLida lida, string nome, long aplicacaoId, CancellationToken ct)
        {
            if (lida.Destino is null || limpeza is null || exclusoes is null)
                return null;

            try
            {
                var linha = await exclusoes.ObterAsync(aplicacaoId, lida.Codigo, ct);
                if (linha is null)
                    return null;

                var pedido = await limpeza.PedirAsync(lida.Destino, lida.Codigo, linha.MotivoExclusao, nome, ct);
                if (!pedido.IsSuccess)
                {
                    log?.LogWarning("A exclusão da Fatia {Fatia} foi gravada, mas a issue de limpeza não: {Erro}", lida.Codigo, pedido.Errors[0].Code);
                    return null;
                }

                var issue = lida.Destino.Issue(pedido.Value);
                try
                {
                    await uow.BeginTransactionAsync();
                    var registrado = linha.RegistrarIssueDeLimpeza(pedido.Value);
                    if (!registrado.IsSuccess)
                        throw new InvalidOperationException(registrado.Errors[0].Code);
                    auditoria?.Registrar("FatiaExcluida", linha.PublicId, AcaoAuditoria.Alterou, null, new { fatia = lida.Codigo, issueDeLimpeza = pedido.Value },
                        new DadosDoRegistro(aplicacaoId, CategoriaAuditoria.Liberacao, UsuarioNome: nome,
                            Verbo: "pediu a limpeza da Fatia", ObjetoCodigo: lida.Codigo));
                    await uow.SaveChangesAsync();
                    await uow.CommitAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await uow.RollbackAsync();
                    uow.DescartarRastreamento();
                    log?.LogWarning(ex, "A issue de limpeza #{Numero} da Fatia {Fatia} foi criada, mas o número não foi gravado", pedido.Value, lida.Codigo);
                }

                return issue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "A exclusão da Fatia {Fatia} foi gravada, mas o pedido da issue de limpeza falhou", lida.Codigo);
                return null;
            }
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
