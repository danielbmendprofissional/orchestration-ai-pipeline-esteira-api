using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Eventos;
using Esteira.Application.Excecoes;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Aprovacoes
{
    // Campos anuláveis de propósito: a ausência cai em `aprovacao.corpo-invalido` (422), não em 400 de binding.
    public sealed record UsarAtalhoCommand(
        Guid EntregaId, Guid FluxoId, string? OrdenadoPor, string? Motivo, bool AceitarBloqueantes, DateOnly? ValidaAte) : IRequest<Result<AtalhoDto>>;

    public sealed record AtalhoDto(IReadOnlyList<EtapaDecididaDto> Etapas, int ExcecoesCriadas);

    public static class AtalhoErros
    {
        public static readonly Erro CorpoInvalido = new("aprovacao.corpo-invalido", "Informe quem ordenou (1 a 200), o motivo (10 a 1000) e, se for o caso, uma validade de até 90 dias.", TipoErro.Failure);
        public static readonly Erro EtapaJaDecidida = new("atalho.etapa-ja-decidida", "O qa ou o hml deste Fluxo já foi concluído ou reprovado.", TipoErro.Conflict);
    }

    // Atalho (spec 05): qa e hml vão a `pulada`, a prd a `aguardando-aprovacao`. Com `AceitarBloqueantes`, o lote da E2b roda NA MESMA transação:
    // lote falhou, nada é gravado. Auditoria na mesma transação; evento por Etapa mudada depois do commit. Nem a pipeline do qa nem o gate são tocados.
    // Texto de pessoa (ordenadoPor, motivo) nunca vai ao log.
    public sealed class UsarAtalhoHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IAcessoAplicacaoQuery acesso, IUnitOfWork uow, IAuditoria auditoria,
        IUsuarioAtual usuario, TimeProvider relogio, IPublicadorDeEventos eventos, ICriadorDeLote lote, ILogger<UsarAtalhoHandler>? log = null,
        IOrquestradorDoFluxo? orquestrador = null, IPessoaRepositorio? pessoas = null, IComentadorDoAtalho? comentador = null)
        : IRequestHandler<UsarAtalhoCommand, Result<AtalhoDto>>
    {
        private const int MaxNome = 200, MinMotivo = 10, MaxMotivo = 1000;
        private const string PrefixoDoLote = "Atalho (ordem superior): ";

        public async Task<Result<AtalhoDto>> Handle(UsarAtalhoCommand request, CancellationToken cancellationToken)
        {
            var entrega = await entregas.ObterPorPublicIdAsync(request.EntregaId, cancellationToken);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == request.FluxoId);
            if (entrega is null || fluxo is null)
                return EntregaErros.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, cancellationToken);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;
            if (!permissao.Pode(OperacaoAplicacao.UsarAtalho))
                return AprovacaoErros.SemPermissao;

            if (OrquestracaoErros.RecusaDecisao(fluxo) is { } recusa)
                return recusa;

            var em = relogio.GetUtcNow().UtcDateTime;
            var ordenadoPor = request.OrdenadoPor;
            var motivo = request.Motivo;
            if (string.IsNullOrWhiteSpace(ordenadoPor) || ordenadoPor.Length > MaxNome
                || string.IsNullOrWhiteSpace(motivo) || motivo.Length is < MinMotivo or > MaxMotivo)
                return AtalhoErros.CorpoInvalido;

            // A validade é conferida pelas mesmas regras do lote (amanhã a 90 dias), sempre que vier e obrigatória com `aceitarBloqueantes`.
            if (request.AceitarBloqueantes || request.ValidaAte is not null)
            {
                var prazo = ExcecaoEntity.ValidarOrdemDeLote(ordenadoPor, PrefixoDoLote + motivo, request.ValidaAte, em);
                if (!prazo.IsSuccess)
                    return AtalhoErros.CorpoInvalido;
            }

            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            var hml = fluxo.Etapa(EtapaDoFluxo.Hml);
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            if (qa.Estado is EstadoEtapa.Concluido or EstadoEtapa.Reprovada || hml.Estado is EstadoEtapa.Concluido or EstadoEtapa.Reprovada)
                return AtalhoErros.EtapaJaDecidida;

            var etapas = new[] { qa, hml, prd };
            var antes = etapas.Select(Estado).ToArray();
            var estadosAntes = etapas.Select(e => e.Estado).ToArray();
            var criadas = 0;

            await uow.BeginTransactionAsync();
            try
            {
                if (request.AceitarBloqueantes)
                {
                    foreach (var etapa in new[] { qa, hml }.Where(e => e.Estado == EstadoEtapa.Bloqueada))
                    {
                        var ambiente = etapa.Etapa == EtapaDoFluxo.Qa ? AmbienteDeploy.Qa : AmbienteDeploy.Hml;
                        var lotado = await lote.CriarAsync(new NovoLoteDoAtalho(
                            entrega.AplicacaoId, fluxo.Id, ambiente, AmbienteDeploy.Producao, ordenadoPor, PrefixoDoLote + motivo, request.ValidaAte!.Value, em), cancellationToken);
                        if (!lotado.IsSuccess)
                        {
                            await uow.RollbackAsync();
                            return Result<AtalhoDto>.Falha(lotado.Errors.ToArray());
                        }

                        criadas += lotado.Value;
                        // Descarrega dentro da transação: o lote seguinte (outro Ambiente de origem, mesmo alvo) já enxerga estas Exceções como cobertas.
                        await uow.SaveChangesAsync();
                    }
                }

                // Etapa já `pulada` fica como está (Atalho idempotente): vale quem pulou primeiro.
                foreach (var etapa in new[] { qa, hml }.Where(e => e.Estado != EstadoEtapa.Pulada))
                {
                    var pulada = etapa.Pular(ordenadoPor, motivo, em);
                    if (!pulada.IsSuccess)
                    {
                        await uow.RollbackAsync();
                        return Result<AtalhoDto>.Falha(pulada.Errors.ToArray());
                    }
                }

                var aplicada = fluxo.AplicarAprovacao(em);
                if (!aplicada.IsSuccess)
                {
                    await uow.RollbackAsync();
                    return Result<AtalhoDto>.Falha(aplicada.Errors.ToArray());
                }

                // E4.3: o hml pulado solta a ocupação (e a vaga na fila) e a fila anda, na mesma transação.
                // E4.5: e cada Fatia do Fluxo ganha a Ação `comentar-atalho` (só quando este Atalho mudou alguma Etapa: o repetido não comenta de novo).
                var mudou = etapas.Select(e => e.Estado).Zip(estadosAntes).Any(p => p.First != p.Second);
                var orquestra = orquestrador is { Ativo: true };
                if (pessoas is not null && (orquestra || (comentador is not null && mudou)))
                {
                    var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
                    // Sem Pessoa registrada só a orquestração (E4 ligada) recusa; o comentário na MR é complemento e o Atalho da E3 segue sem ele.
                    if (pessoa is null && orquestra)
                    {
                        await uow.RollbackAsync();
                        return DecisaoErros.PessoaNaoRegistrada;
                    }

                    if (pessoa is not null)
                    {
                        var contexto = new ContextoDaOrquestracao(entrega.AplicacaoId, pessoa.Id);
                        var orquestrado = orquestra ? await orquestrador!.AoSairDoHmlAsync(contexto, fluxo, cancellationToken) : Result.Sucesso();
                        // E4.7 (critério 25): a pipeline do qa ainda rodava (Etapa `executando`, ou `nao-iniciado` com a pipeline já criada pela Ação): o Atalho a cancela; o SHA segue o da abertura.
                        if (orquestrado.IsSuccess && orquestra && estadosAntes[0] is EstadoEtapa.Executando or EstadoEtapa.NaoIniciado)
                            orquestrado = await orquestrador!.AoPularQaEmExecucaoAsync(contexto, fluxo, cancellationToken);
                        if (orquestrado.IsSuccess && comentador is not null && mudou)
                            orquestrado = await comentador.PedirAsync(contexto, fluxo, ordenadoPor, motivo, pessoa.Nome, cancellationToken);
                        if (!orquestrado.IsSuccess)
                        {
                            await uow.RollbackAsync();
                            return Result<AtalhoDto>.Falha(orquestrado.Errors.ToArray());
                        }
                    }
                }

                if (etapas.Select(e => e.Estado).Zip(estadosAntes).Any(p => p.First != p.Second))
                {
                    auditoria.Registrar("Fluxo", fluxo.PublicId, AcaoAuditoria.Alterou, antes, etapas.Select(Estado).ToArray(),
                        new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Aprovacao,
                            Verbo: $"usou o Atalho (ordenado por {ordenadoPor})", ObjetoCodigo: "atalho", Motivo: motivo));
                }

                await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException or ViolacaoDeUnicidadeException)
            {
                // Aprovar, o webhook ou outro Atalho gravou a Etapa antes (ou outro lote criou a mesma Exceção): o vencedor prevalece.
                await uow.RollbackAsync();
                // Perdeu a corrida do número X.Y.Z (índice único ProjetoId+Versao).
                if (ex is ViolacaoDeUnicidadeException { Restricao: Orquestracao.OrquestracaoErros.IndiceDeVersao })
                    return Orquestracao.OrquestracaoErros.ConflitoDeGravacao;
                return AprovacaoErros.EstadoInvalido;
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            for (var i = 0; i < etapas.Length; i++)
                if (etapas[i].Estado != estadosAntes[i])
                    await PublicarAsync(entrega, fluxo, etapas[i], cancellationToken);

            return Result<AtalhoDto>.Sucesso(new AtalhoDto(etapas.Select(Dto).ToList(), criadas));
        }

        private static object Estado(EtapaFluxoEntity e) => new { etapa = EnumKebab.Texto(e.Etapa), estado = EnumKebab.Texto(e.Estado) };

        private static EtapaDecididaDto Dto(EtapaFluxoEntity e) => new(
            EnumKebab.Texto(e.Etapa), EnumKebab.Texto(e.Estado), e.DecididaPorNome, e.DecididaEm, e.MotivoDaDecisao, e.Autoaprovacao, e.ConfirmadaEm, e.AtualizadaEm);

        // Depois do commit. Falha do tempo real nunca desfaz o Atalho.
        private async Task PublicarAsync(EntregaEntity entrega, FluxoEntity fluxo, EtapaFluxoEntity etapa, CancellationToken ct)
        {
            try
            {
                var aplicacao = await acesso.ObterPublicIdAsync(entrega.AplicacaoId, ct);
                if (aplicacao is null)
                    return;
                await eventos.PublicarAsync(new EntregaAtualizada(
                    aplicacao.Value, entrega.PublicId, fluxo.PublicId, EnumKebab.Texto(etapa.Etapa), EnumKebab.Texto(etapa.Estado)), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log?.LogWarning(ex, "Atalho gravado na Etapa {Etapa} do Fluxo {FluxoId}, mas a publicação do evento falhou", EnumKebab.Texto(etapa.Etapa), fluxo.PublicId);
            }
        }
    }
}
