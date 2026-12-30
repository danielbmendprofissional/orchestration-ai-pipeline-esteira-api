using Esteira.Application.Analises;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Entregas.Queries.Obter;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Auditoria;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Esteira.Application.Entregas.Aprovacoes
{
    // `Etapa` é o texto da rota (qa, hml; a produção tem comando próprio). `Motivo` anulável de propósito: a ausência cai em 422, não em 400 de binding.
    public sealed record AprovarEtapaCommand(Guid EntregaId, Guid FluxoId, string Etapa, string? Motivo) : IRequest<Result<EtapaDecididaDto>>;

    public sealed record ReprovarEtapaCommand(Guid EntregaId, Guid FluxoId, string Etapa, string? Motivo) : IRequest<Result<EtapaDecididaDto>>;

    public sealed record ConfirmarProducaoCommand(Guid EntregaId, Guid FluxoId, string? Motivo) : IRequest<Result<EtapaDecididaDto>>;

    // A Etapa depois da decisão (só o necessário aqui; a leitura completa da Entrega é da E3.4).
    public sealed record EtapaDecididaDto(
        string Etapa, string Estado, string? DecididaPor, DateTime? DecididaEm, string? MotivoDaDecisao, bool Autoaprovacao,
        DateTime? ConfirmadaEm, DateTime AtualizadaEm);

    public static class AprovacaoErros
    {
        public static readonly Erro SemPermissao = new("aprovacao.sem-permissao", "Seu papel não permite esta decisão.", TipoErro.Forbidden);
        public static readonly Erro EstadoInvalido = new("aprovacao.estado-invalido", "A Etapa mudou de estado; recarregue e tente de novo.", TipoErro.Conflict);

        public static Erro ProducaoBloqueada(ContagemDeSeveridade c) => new("aprovacao.producao-bloqueada",
            $"O que o QA achou bloqueia a produção pela Política de segurança (crítica {c.Critica}, alta {c.Alta}, média {c.Media}, baixa {c.Baixa}). Corrija ou peça Exceção.",
            TipoErro.Conflict);

        public static Erro AguardaProjeto(string projeto, bool producao) => new("aprovacao.aguarda-outro-projeto",
            producao ? $"Publique antes o {projeto} em produção." : $"Aprove antes o {projeto} nesta etapa.", TipoErro.Conflict);
    }

    // Aprovar, reprovar e confirmar (spec 05). A autorização parte da Aplicação da Entrega do REGISTRO: Entrega/Fluxo inexistente e pessoa
    // sem papel respondem o mesmo 404; papel sem a ação, 403. Decisão, auditoria e movimento da prd saem num único SaveChanges.
    // Perdedor da corrida (token da Etapa) recebe 409; o texto do motivo nunca vai ao log.
    public sealed class DecidirEtapaHandler(
        IEntregaRepositorio entregas, IAutorizacaoAplicacao autorizacao, IAcessoAplicacaoQuery acesso, IPessoaRepositorio pessoas,
        IUnitOfWork uow, IAuditoria auditoria, IUsuarioAtual usuario, TimeProvider relogio, IPublicadorDeEventos eventos,
        ILogger<DecidirEtapaHandler>? log = null, IOrquestradorDoFluxo? orquestrador = null, IPedidoDeHotfixRepositorio? pedidos = null,
        IProjetoRepositorio? projetos = null, IAnaliseRepositorio? analises = null, IAplicacaoRepositorio? aplicacoes = null,
        IExcecoesVigentesQuery? excecoes = null, IOpcoesDaEntrega? opcoes = null) :
        IRequestHandler<AprovarEtapaCommand, Result<EtapaDecididaDto>>,
        IRequestHandler<ReprovarEtapaCommand, Result<EtapaDecididaDto>>,
        IRequestHandler<ConfirmarProducaoCommand, Result<EtapaDecididaDto>>
    {
        public Task<Result<EtapaDecididaDto>> Handle(AprovarEtapaCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.EntregaId, request.FluxoId, request.Etapa, OperacaoAplicacao.AprovarEtapa, "aprovou a Etapa",
                (etapa, pessoa, entrega, mor, em, quemPediu) => etapa.Aprovar(pessoa, entrega.AbertaPorPessoaId, mor, request.Motivo, em, quemPediu), aprova: true, cancellationToken);

        public Task<Result<EtapaDecididaDto>> Handle(ReprovarEtapaCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.EntregaId, request.FluxoId, request.Etapa, OperacaoAplicacao.AprovarEtapa, "reprovou a Etapa",
                (etapa, pessoa, _, _, em, _) => etapa.Reprovar(pessoa, request.Motivo ?? string.Empty, em), aprova: false, cancellationToken);

        public Task<Result<EtapaDecididaDto>> Handle(ConfirmarProducaoCommand request, CancellationToken cancellationToken)
            => ExecutarAsync(request.EntregaId, request.FluxoId, "prd", OperacaoAplicacao.ConfirmarProducao, "confirmou a produção",
                (etapa, pessoa, entrega, mor, em, _) => etapa.Confirmar(pessoa, entrega.AbertaPorPessoaId, mor, request.Motivo, em), aprova: false, cancellationToken);

        private async Task<Result<EtapaDecididaDto>> ExecutarAsync(
            Guid entregaId, Guid fluxoId, string textoEtapa, OperacaoAplicacao operacao, string verbo,
            Func<EtapaFluxoEntity, PessoaEntity, EntregaEntity, bool, DateTime, long?, Result> transicao, bool aprova, CancellationToken ct)
        {
            EtapaDoFluxo? alvo = textoEtapa switch { "qa" => EtapaDoFluxo.Qa, "hml" => EtapaDoFluxo.Hml, "prd" => EtapaDoFluxo.Prd, _ => null };
            if (alvo is null)
                return EntregaErros.NaoEncontrada;

            var entrega = await entregas.ObterPorPublicIdAsync(entregaId, ct);
            var fluxo = entrega?.Fluxos.FirstOrDefault(f => f.PublicId == fluxoId);
            if (entrega is null || fluxo is null)
                return EntregaErros.NaoEncontrada;

            var permissao = await autorizacao.ObterAcessoAsync(entrega.AplicacaoId, ct);
            if (!permissao.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;
            if (!permissao.Pode(operacao))
                return AprovacaoErros.SemPermissao;

            if (OrquestracaoErros.RecusaDecisao(fluxo) is { } recusa)
                return recusa;

            // ADR-0028: aprovar ou confirmar o front antes da API é recusado; reprovar segue livre.
            if ((aprova || operacao == OperacaoAplicacao.ConfirmarProducao) && projetos is not null)
            {
                var arestas = (await projetos.DependenciasDaAplicacaoAsync(entrega.AplicacaoId, ct) ?? [])
                    .Select(d => (d.ProjetoId, d.DependeDeProjetoId)).ToList();
                if (OrdemDaEntrega.EsperaParaDecidir(fluxo, alvo.Value, entrega.Fluxos, arestas) is { } antesDele)
                {
                    var nome = (await projetos.ObterPorIdAsync(antesDele, ct))?.Nome ?? "de que este depende";
                    return AprovacaoErros.AguardaProjeto(nome, alvo.Value == EtapaDoFluxo.Prd);
                }
            }

            // O que o qa achou já decide a produção: recusa aqui, em vez de a pipeline barrar minutos depois.
            if (operacao == OperacaoAplicacao.ConfirmarProducao && await BloqueioDaProducaoAsync(entrega, fluxo, ct) is { } bloqueio)
                return bloqueio;

            var pessoa = await pessoas.ObterPorSubAsync(usuario.Id, ct);
            if (pessoa is null)
                return DecisaoErros.PessoaNaoRegistrada;

            var etapa = fluxo.Etapa(alvo.Value);
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            var prdAntes = prd.Estado;
            var antes = Estado(etapa);
            var em = relogio.GetUtcNow().UtcDateTime;

            // E3c: no hotfix, quem pediu também não aprova o QA nem o HML.
            long? quemPediu = aprova && pedidos is not null && entrega.PedidoDeHotfixId is { } pedidoId ? await pedidos.ObterQuemPediuAsync(pedidoId, ct) : null;
            var feito = transicao(etapa, pessoa, entrega, usuario.EhMor, em, quemPediu);
            if (!feito.IsSuccess)
                return Result<EtapaDecididaDto>.Falha(feito.Errors.Select(Como422).ToArray());

            if (aprova)
                fluxo.AplicarAprovacao(em);

            auditoria.Registrar("EtapaFluxo", etapa.PublicId, AcaoAuditoria.Alterou, antes, Estado(etapa),
                new DadosDoRegistro(entrega.AplicacaoId, CategoriaAuditoria.Aprovacao, Verbo: verbo, ObjetoCodigo: EnumKebab.Texto(etapa.Etapa),
                    Motivo: etapa.MotivoDaDecisao, Autoaprovacao: etapa.Autoaprovacao));

            // E4.3: com Features:E4 a decisão e a orquestração (reserva, fila, Ação do bot) saem na MESMA transação; desligada, é a E3.
            var orquestrando = orquestrador is { Ativo: true };
            if (orquestrando)
                await uow.BeginTransactionAsync();

            try
            {
                if (orquestrando)
                {
                    var contexto = new ContextoDaOrquestracao(entrega.AplicacaoId, pessoa.Id);
                    var orquestrado = alvo == EtapaDoFluxo.Prd
                        ? await orquestrador!.AoConfirmarProducaoAsync(contexto, fluxo, ct)
                        : aprova
                            ? await orquestrador!.AoAprovarAsync(contexto, fluxo, etapa, ct)
                            : alvo == EtapaDoFluxo.Hml && etapa.Estado == EstadoEtapa.Reprovada
                                ? await orquestrador!.AoSairDoHmlAsync(contexto, fluxo, ct)
                                : Result.Sucesso();
                    if (!orquestrado.IsSuccess)
                    {
                        await uow.RollbackAsync();
                        return Result<EtapaDecididaDto>.Falha(orquestrado.Errors.ToArray());
                    }
                }

                await uow.SaveChangesAsync();
                if (orquestrando)
                    await uow.CommitAsync();
            }
            catch (Exception ex) when (ex is ConcorrenciaOtimistaException || (orquestrando && ex is ViolacaoDeUnicidadeException))
            {
                // Outra decisão, o webhook ou o esteira-abrir gravou a Etapa antes: o vencedor prevalece e esta chamada perde.
                // A decisão perdedora não é idempotente (autor e motivo diferem): 409.
                if (orquestrando)
                    await uow.RollbackAsync();
                // E4b.2: perdeu a corrida do número X.Y.Z (índice único ProjetoId+Versao).
                if (ex is ViolacaoDeUnicidadeException { Restricao: OrquestracaoErros.IndiceDeVersao })
                    return OrquestracaoErros.ConflitoDeGravacao;
                return AprovacaoErros.EstadoInvalido;
            }
            catch when (orquestrando)
            {
                await uow.RollbackAsync();
                throw;
            }

            await PublicarAsync(entrega, fluxo, etapa, ct);
            if (etapa != prd && prd.Estado != prdAntes)
                await PublicarAsync(entrega, fluxo, prd, ct);

            return Result<EtapaDecididaDto>.Sucesso(new EtapaDecididaDto(
                EnumKebab.Texto(etapa.Etapa), EnumKebab.Texto(etapa.Estado), etapa.DecididaPorNome, etapa.DecididaEm, etapa.MotivoDaDecisao,
                etapa.Autoaprovacao, etapa.ConfirmadaEm, etapa.AtualizadaEm));
        }

        private static object Estado(EtapaFluxoEntity e) => new
        {
            estado = EnumKebab.Texto(e.Estado), e.Autoaprovacao, confirmada = e.ConfirmadaEm is not null
        };

        // O domínio devolve o erro de corpo como Validation (400); a rota responde 422.
        private static Erro Como422(Erro erro)
            => erro.Code == "aprovacao.corpo-invalido" ? new Erro(erro.Code, erro.Message, TipoErro.Failure) : erro;

        // Depois do commit. Falha do tempo real nunca desfaz a decisão.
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
                log?.LogWarning(ex, "Decisão gravada na Etapa {Etapa} do Fluxo {FluxoId}, mas a publicação do evento falhou", EnumKebab.Texto(etapa.Etapa), fluxo.PublicId);
            }
        }

        private async Task<Erro?> BloqueioDaProducaoAsync(EntregaEntity entrega, FluxoEntity fluxo, CancellationToken ct)
        {
            if (opcoes?.E1bLigada != true || analises is null || aplicacoes is null || excecoes is null)
                return null;

            var doQa = await analises.ListarArtefatoDoQaAsync(fluxo.Id, ct);
            var politica = doQa is { Count: > 0 } ? await aplicacoes.ObterPoliticaAsync(entrega.AplicacaoId, AmbientePolitica.Producao, ct) : null;
            if (politica is null)
                return null;

            var cobertas = await excecoes.ObterChavesCobertasAsync(entrega.AplicacaoId, AmbienteDeploy.Producao, ct);
            var avaliacao = AvaliadorDoGate.Avaliar(doQa, politica, cobertas, MomentoDoGate.Gate);
            return avaliacao.Decisao == DecisaoGate.Bloqueado ? AprovacaoErros.ProducaoBloqueada(avaliacao.Contagem) : null;
        }
    }
}
