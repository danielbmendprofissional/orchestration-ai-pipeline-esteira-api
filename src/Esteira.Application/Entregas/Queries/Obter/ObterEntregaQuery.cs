using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using System.Text.Json.Serialization;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using MediatR;

namespace Esteira.Application.Entregas.Queries.Obter
{
    public static class EntregaErros
    {
        // Mesmo erro para Entrega inexistente e sem acesso: a rota não revela existência.
        public static readonly Erro NaoEncontrada = new("entrega.nao-encontrada", "Entrega não encontrada.", TipoErro.NotFound);
    }

    // `GitLab:Url` (E1b): base para montar o link da pipeline no servidor. Nulo quando ausente.
    public interface IUrlDoGitLab
    {
        string? Base { get; }
    }

    public sealed record ProjetoDoFluxo(long Id, Guid PublicId, string Nome, string Caminho, bool DaPropriaEsteira = false, bool HmlDesligado = false);

    // A Entrega (com Fluxos, Fatias e Etapas) e os nomes que a resposta precisa; AplicacaoId vem de Entrega.AplicacaoId.
    // `NoLugarDaAplicacao`: a API não tem tela, então a documentação dela é o link que a Etapa mostra.
    public sealed record DocumentacaoDaLeitura(long ProjetoId, AmbienteDeploy Ambiente, string? Url, bool NoLugarDaAplicacao);

    public sealed record EntregaParaLeitura(
        EntregaEntity Entrega, Guid AplicacaoPublicId, string AplicacaoNome, string AbertaPorNome, IReadOnlyList<ProjetoDoFluxo> Projetos,
        OrquestracaoDaLeitura? Orquestracao = null, LiberacaoDaLeitura? Liberacao = null,
        IReadOnlyList<Esteira.Domain.Entregas.RollbackDoProjetoEntity>? Rollbacks = null,
        // E6 review: todos os Fluxos (com Etapas e Fatias) dos Projetos da Entrega e as dependências da Aplicação (ProjetoId depende de DependeDeProjetoId
        // base de `alvoDoRollback`, `podeReverter` e `podeDesvincular`. Ausentes: só os Fluxos da própria Entrega e nenhuma dependência.
        IReadOnlyList<Esteira.Domain.Entregas.FluxoEntity>? FluxosDosProjetos = null,
        IReadOnlyList<(long ProjetoId, long DependeDeProjetoId)>? Dependencias = null,
        // E3c.6: Id da Pessoa que pediu o hotfix (só na Entrega de hotfix); quem pediu não aprova o QA nem o HML.
        long? PedidoDeHotfixPorPessoaId = null,
        // E3c: issue e motivo do pedido (só na Entrega de hotfix), para a tela mostrar a correção mesmo com a Entrega concluída.
        long? PedidoDeHotfixIssue = null, string? PedidoDeHotfixMotivo = null,
        // A documentação cadastrada por Projeto e Ambiente, já com o endereço.
        IReadOnlyList<DocumentacaoDaLeitura>? Documentacoes = null);

    // E7.6: o que a Liberação tem sobre a Entrega. Fatias = as LiberacaoDaFatia da Entrega; Flags = as linhas de flag de produção dos Projetos dos
    // Fluxos; Divergentes = (Projeto, Fatia) com DivergenciaDeFlag aberta.
    public sealed record LiberacaoDaLeitura(
        IReadOnlyList<LiberacaoDaFatiaEntity> Fatias, IReadOnlyList<FlagDoAmbienteEntity> Flags, IReadOnlyList<(long ProjetoId, string Codigo)> Divergentes);

    // E4.5: o que a orquestração tem sobre os Fluxos da Entrega. Fila na ordem FIFO por Projeto×Ambiente (Posicao = 1 é o próximo);
    // Ocupacoes do Projeto×Ambiente; Deploys por Etapa; PublicIds dos Fluxos citados (ocupante, quem superou, vizinhos de fila).
    public sealed record FilaDaLeitura(long ProjetoId, AmbienteDeploy Ambiente, long FluxoId, int Posicao);

    public sealed record OcupacaoDaLeitura(long ProjetoId, AmbienteDeploy Ambiente, long FluxoId);

    public sealed record DeployDaLeitura(long EtapaFluxoId, string Destino, int Ordem, EstadoDeploy Estado);

    public sealed record OrquestracaoDaLeitura(
        IReadOnlyList<FilaDaLeitura> Fila, IReadOnlyList<OcupacaoDaLeitura> Ocupacoes, IReadOnlyList<DeployDaLeitura> Deploys,
        IReadOnlyDictionary<long, Guid> PublicIdsDosFluxos, IReadOnlyDictionary<long, QaDoSuperador>? QaDosSuperadores = null,
        IReadOnlyDictionary<long, IReadOnlyList<string>>? VersoesDosProjetos = null, IReadOnlyDictionary<long, AcaoBotEntity>? UltimaAcaoDeRotulo = null,
        // X6 (critério 8): as Ações `reexecutar` dos Fluxos da Entrega, para a leitura aplicar a trava de segundo clique da rota.
        IReadOnlyList<AcaoBotEntity>? Reexecucoes = null,
        // As Ações `reverter` dos Fluxos da Entrega: guardam a pipeline de cada rollback.
        IReadOnlyList<AcaoBotEntity>? Reversoes = null,
        // As Ações de disparo que falharam: dizem à tela por que a Etapa falhou antes de existir pipeline.
        IReadOnlyList<AcaoBotEntity>? DisparosFalhos = null,
        // As Ações `liberar` e `aplicar-flags`: a pipeline que liga ou desliga cada flag.
        IReadOnlyList<AcaoBotEntity>? Liberacoes = null,
        // As Ações que escrevem no GitLab, para a tela avisar que ainda espera a resposta dele.
        IReadOnlyList<AcaoBotEntity>? Escritas = null);

    // E4.8: o qa de quem superou outro Fluxo (pode ser de outra Entrega): estado e se algum Deploy dele já concluiu.
    public sealed record QaDoSuperador(EstadoEtapa Estado, bool TemDeployConcluido);

    public interface IEntregaQuery
    {
        Task<EntregaParaLeitura?> ObterAsync(Guid entregaPublicId, CancellationToken cancellationToken = default);
    }

    public sealed record IdNomeDto(Guid Id, string Nome);

    public sealed record NomeDto(string Nome);

    // E4.8: FlagLigadoNoQaAteOProximoDeploy só vale na Fatia de Fluxo Superado cujo flag estava ligado no qa.
    // E7.6: `Liberacao` só com Features:E7 e a Fatia já com Liberação (o Fluxo chegou à produção); senão sai omitido.
    public sealed record FatiaDaEntregaDto(
        string Codigo, bool ComFlag, bool FlagLigadoNoQaAteOProximoDeploy = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LiberacaoDaFatiaDto? Liberacao = null,
        // E6.5: só com Features:E6.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ComContract = null);

    // E7.6: Estado em kebab-case (aguardando, liberando, liberada, falha-ao-liberar); DecididaPor nulo sem decisão.
    public sealed record LiberacaoDaFatiaDto(string Estado, bool SemFlag, string? DecididaPor, bool Autoaprovacao,
        // Só na Fatia excluída: a tela diz quem, quando e por quê.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExcluidaPor = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTime? ExcluidaEm = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MotivoDaExclusao = null);

    // E7.6: o flag de produção da Fatia no Projeto do Fluxo. Estado: aplicado, aplicando ou falhou; Divergente: o cluster difere do banco.
    public sealed record FlagDeProducaoDto(string Fatia, bool Ligado, string Estado, bool Divergente,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PipelineUrl = null,
        // Deploy e smoke passaram, mas a pipeline não conseguiu registrar o resultado.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? ResultadoNaoRegistrado = null);

    public sealed record PuladaDto(string? Por, string? Motivo);

    // E3: decisão da Etapa (nulos sem decisão; sem flag).
    public sealed record EtapaDto(
        string Etapa, string Estado, string? CodigoFalha, PuladaDto? Pulada, string? PipelineUrl, DateTime AtualizadaEm,
        string? DecididaPor, DateTime? DecididaEm, string? MotivoDaDecisao, bool Autoaprovacao, DateTime? ConfirmadaEm,
        int Tentativas, IReadOnlyList<DeployDto> Deploys, bool PodeReexecutar,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LinkDaAplicacao = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LinkDaDocumentacao = null);

    // E4.5: um Destino da Etapa (Deploy por Destino), na ordem de execução.
    public sealed record DeployDto(string Destino, string Estado);

    // E4b: versão do Fluxo na leitura (só com Features:E4 e Features:E4b ligadas; senão o campo sai nulo).
    public sealed record RotuloDaVersaoDto(string Estado, DateTime? AplicadoEm);

    public sealed record VersaoDoFluxoDto(string? Numero, string? Prevista, bool PrevistaProvisoria, RotuloDaVersaoDto Rotulo);

    public sealed record FluxoDaEntregaDto(
        Guid Id, IdNomeDto Projeto, string TipoMudanca, string? Sha, IReadOnlyList<FatiaDaEntregaDto> Fatias, IReadOnlyList<EtapaDto> Etapas,
        PermissoesDoFluxoDto Permissoes, string Estado, int? PosicaoNaFila, Guid? OcupadoPor, Guid? SuperadoPor, VersaoDoFluxoDto? Versao = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<FlagDeProducaoDto>? FlagsDeProducao = null,
        // E6.5: só com Features:E6 e só no Fluxo cancelado / com rollback.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CancelamentoDoFluxoDto? Cancelamento = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RollbackDoFluxoDto? Rollback = null,
        // E6 review: o que o rollback deste Fluxo publicado devolveria (SHA e versão do Fluxo anterior); nulo (omitido) sem alvo ou sem Features:E6.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AlvoDoRollbackDto? AlvoDoRollback = null,
        // ADR-0028: nome do Projeto que este Fluxo está esperando (a API); omitido quando não espera ninguém.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AguardaProjeto = null,
        // ADR-0028: ids dos Projetos de que o deste Fluxo depende (o front depende da API); omitido quando não depende de ninguém.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? DependeDe = null,
        bool AguardandoGitLab = false,
        // Os horários e a versão que voltou, para a linha do tempo da Entrega; só no Fluxo com rollback.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DatasDoRollbackDto? DatasDoRollback = null);

    public sealed record DatasDoRollbackDto(DateTime PedidoEm, DateTime? ConcluidoEm, string? VersaoAtual = null);

    public sealed record AlvoDoRollbackDto(string Sha, string? Versao);

    // E6.5: Destino em kebab-case (reverter, absorver); `Por` é o nome de quem cancelou.
    public sealed record CancelamentoDoFluxoDto(string Destino, string Motivo, string Por, DateTime Em);

    // E6.5: Estado em kebab-case (pedido, executando, concluido, falhou); `Por` é o nome de quem pediu.
    public sealed record RollbackDoFluxoDto(string Estado, string ShaAlvo, string Motivo, string Por, bool ContractIgnorado, string? PipelineUrl = null);

    public sealed record EntregaDto(
        Guid Id, IdNomeDto Aplicacao, NomeDto AbertaPor, DateTime AbertaEm, string Estado, string? VezDe, IReadOnlyList<FluxoDaEntregaDto> Fluxos,
        string? Nome = null, string Tipo = "normal",
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HotfixDaEntregaDto? Hotfix = null);

    // E3c: o pedido que originou a Entrega de hotfix (omitido nas demais).
    public sealed record HotfixDaEntregaDto(long Issue, string Motivo);

    public sealed record ObterEntregaQuery(Guid Id) : IRequest<Result<EntregaDto>>;

    // `pessoas`/`usuario`/`opcoes` ausentes: sem permissões de ação (tudo false).
    public sealed class ObterEntregaHandler(
        IEntregaQuery query, IAutorizacaoAplicacao autorizacao, IUrlDoGitLab gitlab,
        IPessoaRepositorio? pessoas = null, IUsuarioAtual? usuario = null, IOpcoesDeAprovacao? opcoes = null,
        IOpcoesDaOrquestracao? orquestracao = null, TimeProvider? relogio = null, IUrlDosAmbientes? ambientes = null)
        : IRequestHandler<ObterEntregaQuery, Result<EntregaDto>>
    {
        public async Task<Result<EntregaDto>> Handle(ObterEntregaQuery request, CancellationToken cancellationToken)
        {
            var leitura = await query.ObterAsync(request.Id, cancellationToken);
            if (leitura is null)
                return EntregaErros.NaoEncontrada;

            var acesso = await autorizacao.ObterAcessoAsync(leitura.Entrega.AplicacaoId, cancellationToken);
            if (!acesso.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;

            var entrega = leitura.Entrega;
            var projetos = leitura.Projetos.ToDictionary(p => p.Id);

            var e3 = opcoes?.E3Ligada ?? false;
            // E7 só vale com a E4 (a Liberação parte da produção concluída pelo bot); desligada, a leitura é a da E5.
            var e7 = (orquestracao?.E4Ligada ?? false) && (orquestracao?.E7Ligada ?? false);
            // E6 só vale com a E4; desligada, a leitura é a da E7 (sem cancelamento, rollback, contract nem em-rollback).
            var e6 = (orquestracao?.E4Ligada ?? false) && (orquestracao?.E6Ligada ?? false);
            var rollbacks = e6 ? leitura.Rollbacks ?? [] : [];
            var contextoE6 = new LeituraDoCancelamentoERollback.Contexto(
                rollbacks, leitura.FluxosDosProjetos ?? entrega.Fluxos, leitura.Dependencias ?? [], projetos);
            var dadosE7 = e7 ? leitura.Liberacao ?? new LiberacaoDaLeitura([], [], []) : null;
            var regra = EstadoNaLeitura.De(orquestracao);
            var estado = regra.DaEntrega(entrega, rollbacks, dadosE7?.Fatias ?? []);
            var abriu = false;
            var pediu = false;
            if ((e3 || e7) && pessoas is not null && usuario is not null)
            {
                var leitor = await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken);
                abriu = leitor?.Id == entrega.AbertaPorPessoaId;
                pediu = leitor is not null && leitor.Id == leitura.PedidoDeHotfixPorPessoaId;
            }

            // E4 desligada: leitura como a da E3 (sem fila, ocupação, Deploys nem botões novos).
            var e4 = orquestracao?.E4Ligada ?? false;
            // E4b só vale com a E4 ligada: desligada, a leitura não traz versao nem as duas permissões novas.
            var e4b = e4 && (orquestracao?.E4bLigada ?? false);
            var agora = (relogio ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            var prazo = TimeSpan.FromMinutes(orquestracao is { PrazoDaReexecucaoMinutos: > 0 } ? orquestracao.PrazoDaReexecucaoMinutos : 15);
            var o = e4 ? leitura.Orquestracao : null;

            var fluxos = entrega.Fluxos.Select(f =>
            {
                var projeto = projetos.GetValueOrDefault(f.ProjetoId);
                var naFila = !f.Vivo ? null : o?.Fila.FirstOrDefault(x => x.FluxoId == f.Id);
                var estadoDoFluxo = regra.DoFluxo(f, naFila is not null, rollbacks);
                // X6 (critério 8): o mesmo predicado da rota Reexecutar (trava de segundo clique e Projeto da própria Esteira).
                bool ReexecucaoRecusada(EtapaFluxoEntity e)
                {
                    var chave = RegrasDaReexecucao.ChaveDaTentativaAtual(entrega.AplicacaoId, f, e);
                    var tentativaAtual = chave is null ? null : o?.Reexecucoes?.FirstOrDefault(a => a.ChaveIdempotencia == chave);
                    return RegrasDaReexecucao.Recusa(f, e, projeto?.DaPropriaEsteira == true, tentativaAtual, agora, prazo);
                }
                // ADR-0028: quem este Fluxo espera, para disparar o qa ou para a decisão que está aberta nele.
                var arestas = leitura.Dependencias ?? [];
                var aberta = f.Etapas.FirstOrDefault(e => e.Estado == EstadoEtapa.AguardandoAprovacao && e.ConfirmadaEm is null);
                var esperaDecidir = aberta is null ? null : OrdemDaEntrega.EsperaParaDecidir(f, aberta.Etapa, entrega.Fluxos, arestas);
                var espera = esperaDecidir
                    ?? (f.Vivo && f.Etapa(EtapaDoFluxo.Qa).Estado == EstadoEtapa.NaoIniciado ? OrdemDaEntrega.EsperaParaDisparar(f, entrega.Fluxos, arestas) : null);
                var permissoes = PermissoesDoFluxo.Calcular(f, acesso, abriu, e3, e4, naFilaDoHml: naFila?.Ambiente == AmbienteDeploy.Hml, leitorPediu: pediu, reexecucaoRecusada: ReexecucaoRecusada);
                if (esperaDecidir is not null)
                    permissoes = permissoes with { PodeAprovar = false, PodeConfirmarProducao = false };
                DocumentacaoDaLeitura? DocumentacaoDaEtapa(EtapaFluxoEntity e)
                    => Queries.Obter.LinkDaAplicacao.AmbientePublicado(e.Etapa, e.Estado) is { } ambiente
                        ? leitura.Documentacoes?.FirstOrDefault(d => d.ProjetoId == f.ProjetoId && d.Ambiente == ambiente && d.Url is not null)
                        : null;
                return new FluxoDaEntregaDto(
                    f.PublicId,
                    new IdNomeDto(projeto?.PublicId ?? Guid.Empty, projeto?.Nome ?? string.Empty),
                    EnumKebab.Texto(f.TipoMudanca),
                    f.Sha,
                    f.Fatias.Select(x => new FatiaDaEntregaDto(x.CodigoFatia, x.ComFlag, x.ComFlag && FlagLigadoNoQa(o, f), LiberacaoDaFatia(dadosE7, x.CodigoFatia), e6 ? x.ComContract : null)).ToList(),
                    EtapasNaLeitura.Visiveis(f, projeto).Select(e => new EtapaDto(
                        EnumKebab.Texto(e.Etapa),
                        EnumKebab.Texto(e.Estado),
                        MotivoDaFalha(o, f.Id, e),
                        e.Estado == EstadoEtapa.Pulada ? new PuladaDto(e.PuladaPor, e.PuladaMotivo) : null,
                        MontarUrl(projeto?.Caminho, e.PipelineGitLabId)
                            ?? (e.Estado == EstadoEtapa.Falhou ? LinkDaPipeline.Lista(gitlab, projeto?.Caminho) : null),
                        e.AtualizadaEm,
                        e.DecididaPorNome,
                        e.DecididaEm,
                        e.MotivoDaDecisao,
                        e.Autoaprovacao,
                        e.ConfirmadaEm,
                        e4 ? e.TentativasDeDisparo : 0,
                        DeploysDaEtapa(o, e),
                        e4 && PermissoesDoFluxo.PodeReexecutar(f, e, acesso, ReexecucaoRecusada),
                        DocumentacaoDaEtapa(e) is { NoLugarDaAplicacao: true }
                            ? null
                            : LinkDaAplicacao.Montar(ambientes?.Modelo, projeto?.Caminho, e.Etapa, e.Estado),
                        DocumentacaoDaEtapa(e)?.Url)).ToList(),
                    PermissoesDoCancelamentoERollback(
                        PermissoesDaLiberacao(
                            PermissoesDaVersao(permissoes, e4b, entrega, f, acesso, o, agora, prazo),
                            dadosE7, estado, entrega, f, acesso, abriu),
                        e6, entrega, f, acesso, contextoE6),
                    EnumKebab.Texto(estadoDoFluxo.Estado),
                    naFila?.Posicao,
                    OcupadoPor(o, naFila, f),
                    PublicIdDoFluxo(o, f.SuperadoPorFluxoId),
                    e4b ? VersaoDoFluxo(f, projeto, o) : null,
                    FlagsDeProducao(dadosE7, f, codigo => MontarUrl(projeto?.Caminho, AcaoDaLiberacao(o, f.Id, codigo)?.PipelineId),
                        codigo => AcaoDaLiberacao(o, f.Id, codigo)?.CodigoErro == AcaoBotEntity.ResultadoNaoRegistrado),
                    e6 ? LeituraDoCancelamentoERollback.Cancelamento(f) : null,
                    e6 ? LeituraDoCancelamentoERollback.Rollback(f, rollbacks, MontarUrl(projeto?.Caminho, PipelineDoRollback(o, f.Id))) : null,
                    e6 ? LeituraDoCancelamentoERollback.Alvo(f, contextoE6) : null,
                    espera is { } outro ? projetos.GetValueOrDefault(outro)?.Nome ?? string.Empty : null,
                    arestas.Where(a => a.ProjetoId == f.ProjetoId && projetos.ContainsKey(a.DependeDeProjetoId))
                        .Select(a => projetos[a.DependeDeProjetoId]!.PublicId).ToList() is { Count: > 0 } dependeDe ? dependeDe : null,
                    EsperaDoGitLab.De(f, o?.Escritas, agora),
                    e6 ? LeituraDoCancelamentoERollback.Datas(f, contextoE6) : null);
            }).ToList();

            return Result<EntregaDto>.Sucesso(new EntregaDto(
                entrega.PublicId,
                new IdNomeDto(leitura.AplicacaoPublicId, leitura.AplicacaoNome),
                new NomeDto(leitura.AbertaPorNome),
                entrega.AbertaEm,
                EnumKebab.Texto(estado.Estado),
                estado.VezDe is null ? null : EnumKebab.Texto(estado.VezDe.Value),
                fluxos,
                entrega.Nome,
                EnumKebab.Texto(entrega.Tipo),
                leitura.PedidoDeHotfixIssue is { } issue && leitura.PedidoDeHotfixMotivo is { } motivo ? new HotfixDaEntregaDto(issue, motivo) : null));
        }

        // E6.5: as três permissões novas e os motivos saem das mesmas regras das rotas; sem Features:E6 ficam nulas (omitidas).
        private static PermissoesDoFluxoDto PermissoesDoCancelamentoERollback(
            PermissoesDoFluxoDto basica, bool e6, EntregaEntity entrega, FluxoEntity fluxo, AcessoAplicacao acesso, LeituraDoCancelamentoERollback.Contexto contexto)
            => e6 ? LeituraDoCancelamentoERollback.Permissoes(basica, entrega, fluxo, acesso, contexto) : basica;

        // E7.6: as três permissões novas saem dos predicados das rotas (RegrasDaLiberacao); sem Features:E7 ficam nulas (campo omitido).
        private static PermissoesDoFluxoDto PermissoesDaLiberacao(
            PermissoesDoFluxoDto basica, LiberacaoDaLeitura? dados, EstadoDaEntrega estado, EntregaEntity entrega, FluxoEntity fluxo, AcessoAplicacao acesso, bool abriu)
            => dados is null
                ? basica
                : basica with
                {
                    PodeLiberar = RegrasDaLiberacao.PodeLiberar(fluxo, estado, acesso, abriu),
                    PodeReexecutarLiberacao = RegrasDaLiberacao.PodeReexecutar(fluxo, acesso, dados.Fatias),
                    PodeDesligar = RegrasDaLiberacao.PodeDesligar(fluxo, acesso, dados.Fatias, dados.Flags),
                    PodeReaplicar = RegrasDaLiberacao.PodeReaplicar(fluxo, acesso, dados.Fatias, dados.Flags),
                    PodeExcluir = acesso.Pode(OperacaoAplicacao.ExcluirFatia),
                    PodeLiberarDepois = RegrasDaLiberacao.PodeLiberarDepois(
                        fluxo, entrega.LiberacaoDecididaEm is not null, acesso, abriu, dados.Fatias, dados.Flags)
                };

        private static LiberacaoDaFatiaDto? LiberacaoDaFatia(LiberacaoDaLeitura? dados, string codigo)
            => dados?.Fatias.FirstOrDefault(l => l.CodigoFatia == codigo.ToUpperInvariant()) is { } l
                ? new LiberacaoDaFatiaDto(EnumKebab.Texto(l.Estado), l.SemFlag, l.DecididaPorNome, l.Autoaprovacao,
                    l.ExcluidaPorNome, l.ExcluidaEm, l.MotivoExclusao)
                : null;

        // A Ação mais nova manda: ainda sem pipeline (esperando o outro Projeto), não há link, em vez do link da anterior.
        private static AcaoBotEntity? AcaoDaLiberacao(OrquestracaoDaLeitura? o, long fluxoId, string codigo)
            => o?.Liberacoes?.Where(a => a.FluxoId == fluxoId
                    && (a.Comentario ?? string.Empty).Split(',', StringSplitOptions.TrimEntries).Contains(codigo, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(a => a.PedidaEm).ThenByDescending(a => a.Id).FirstOrDefault();

        private static IReadOnlyList<FlagDeProducaoDto>? FlagsDeProducao(
            LiberacaoDaLeitura? dados, FluxoEntity fluxo, Func<string, string?> pipeline, Func<string, bool> semRegistro)
            => dados?.Flags.Where(x => x.ProjetoId == fluxo.ProjetoId && fluxo.Fatias.Any(f => f.ComFlag && f.CodigoFatia.Equals(x.CodigoFatia, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(x => x.CodigoFatia, StringComparer.Ordinal)
                .Select(x => new FlagDeProducaoDto(x.CodigoFatia, x.Ligado, EnumKebab.Texto(x.Estado), dados.Divergentes.Contains((x.ProjetoId, x.CodigoFatia)), pipeline(x.CodigoFatia),
                    semRegistro(x.CodigoFatia) ? true : null)).ToList();

        // E4b: as duas permissões novas saem do predicado único das rotas (RegrasDaVersao).
        private static PermissoesDoFluxoDto PermissoesDaVersao(
            PermissoesDoFluxoDto basica, bool e4b, EntregaEntity entrega, FluxoEntity fluxo, AcessoAplicacao acesso,
            OrquestracaoDaLeitura? o, DateTime agora, TimeSpan prazo)
            => !e4b
                ? basica
                : basica with
                {
                    PodeAlterarTipo = RegrasDaVersao.PodeAlterarTipo(entrega, fluxo, acesso),
                    PodeReaplicarRotulo = RegrasDaVersao.PodeReaplicarRotulo(fluxo, UltimaAcaoDeRotulo(o, fluxo), agora, prazo, acesso)
                };

        private static AcaoBotEntity? UltimaAcaoDeRotulo(OrquestracaoDaLeitura? o, FluxoEntity fluxo)
            => o?.UltimaAcaoDeRotulo is { } acoes && acoes.TryGetValue(fluxo.Id, out var acao) ? acao : null;

        // E4b: `prevista` é o número que o Fluxo receberia agora (nulo com número, Superado, no Projeto da própria Esteira ou sem as versões do Projeto);
        // provisória enquanto a produção está ocupada por outro Fluxo. O estado do rótulo é calculado, nunca gravado.
        private static VersaoDoFluxoDto VersaoDoFluxo(FluxoEntity fluxo, ProjetoDoFluxo? projeto, OrquestracaoDaLeitura? o)
        {
            string? prevista = null;
            var provisoria = false;
            if (fluxo.Versao is null && fluxo.Vivo && projeto is { DaPropriaEsteira: false }
                && o?.VersoesDosProjetos is { } versoes)
            {
                // Projeto sem nenhuma versão gravada não tem chave no dicionário: a primeira prevista é 1.0.0.
                VersaoPublicada? maior = null;
                foreach (var texto in versoes.TryGetValue(fluxo.ProjetoId, out var textos) ? textos : [])
                {
                    var lida = VersaoPublicada.Criar(texto);
                    if (lida.IsSuccess && lida.Value.CompareTo(maior) > 0)
                        maior = lida.Value;
                }

                prevista = VersaoPublicada.Proxima(fluxo.TipoMudanca, maior).ToString();
                provisoria = o.Ocupacoes.Any(x => x.ProjetoId == fluxo.ProjetoId && x.Ambiente == AmbienteDeploy.Producao && x.FluxoId != fluxo.Id);
            }

            var estado = EstadoDoRotulo.Calcular(fluxo, UltimaAcaoDeRotulo(o, fluxo), flagLigada: true);
            return new VersaoDoFluxoDto(fluxo.Versao, prevista, provisoria, new RotuloDaVersaoDto(EnumKebab.Texto(estado), fluxo.RotuladoEm));
        }

        // `acao-bot.falhou` é genérico: a tela recebe o código de erro do disparo mais recente daquele Fluxo e Ambiente.
        private static string? MotivoDaFalha(OrquestracaoDaLeitura? o, long fluxoId, EtapaFluxoEntity etapa)
        {
            if (etapa.CodigoFalha != EtapaFluxoEntity.CodigoFalhaDeDisparo)
                return etapa.CodigoFalha;

            AmbienteDeploy? ambiente = etapa.Etapa switch
            {
                EtapaDoFluxo.Qa => AmbienteDeploy.Qa,
                EtapaDoFluxo.Hml => AmbienteDeploy.Hml,
                EtapaDoFluxo.Prd => AmbienteDeploy.Producao,
                _ => null,
            };
            return o?.DisparosFalhos?.Where(a => a.FluxoId == fluxoId && a.Ambiente == ambiente).OrderByDescending(a => a.Id).FirstOrDefault()?.CodigoErro
                ?? etapa.CodigoFalha;
        }

        private static IReadOnlyList<DeployDto> DeploysDaEtapa(OrquestracaoDaLeitura? o, EtapaFluxoEntity etapa)
            => o is null
                ? []
                : o.Deploys.Where(d => d.EtapaFluxoId == etapa.Id).OrderBy(d => d.Ordem)
                    .Select(d => new DeployDto(d.Destino, EnumKebab.Texto(d.Estado))).ToList();

        // E4.8 (critério 26): o `esteira-abrir` do qa devolve feature_flags como estado completo do Ambiente, então o flag da Fatia de um Fluxo Superado
        // que recebeu o deploy no qa (Etapa qa aguardando-aprovacao/concluido ou algum Deploy concluído; o Sha sozinho não prova, ele nasce na abertura)
        // segue ligado até o deploy do Fluxo que o superou chegar (mesma evidência no qa dele; `pulada` e `falhou` sem Deploy concluído não desligam).
        // Sem o estado do superador na leitura, segue ligado.
        private static bool FlagLigadoNoQa(OrquestracaoDaLeitura? o, FluxoEntity fluxo)
        {
            if (o is null || !fluxo.Superado || fluxo.SuperadoPorFluxoId is not { } superador)
                return false;

            var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
            var recebeuDeploy = qa.Estado is EstadoEtapa.AguardandoAprovacao or EstadoEtapa.Concluido
                || o.Deploys.Any(d => d.EtapaFluxoId == qa.Id && d.Estado == EstadoDeploy.Concluido);
            if (!recebeuDeploy)
                return false;

            if (o.QaDosSuperadores is null || !o.QaDosSuperadores.TryGetValue(superador, out var dele))
                return true;

            return !(dele.Estado is EstadoEtapa.AguardandoAprovacao or EstadoEtapa.Concluido || dele.TemDeployConcluido);
        }

        // O Fluxo que ocupa o Ambiente pelo qual este espera (nulo fora da fila ou se a vaga é dele).
        private static Guid? OcupadoPor(OrquestracaoDaLeitura? o, FilaDaLeitura? naFila, FluxoEntity fluxo)
        {
            var ocupacao = naFila is null ? null : o?.Ocupacoes.FirstOrDefault(x => x.ProjetoId == naFila.ProjetoId && x.Ambiente == naFila.Ambiente);
            return ocupacao is null || ocupacao.FluxoId == fluxo.Id ? null : PublicIdDoFluxo(o, ocupacao.FluxoId);
        }

        private static Guid? PublicIdDoFluxo(OrquestracaoDaLeitura? o, long? fluxoId)
            => fluxoId is { } id && o is not null && o.PublicIdsDosFluxos.TryGetValue(id, out var publicId) ? publicId : null;

        private static long? PipelineDoRollback(OrquestracaoDaLeitura? o, long fluxoId)
            => o?.Reversoes?.Where(a => a.FluxoId == fluxoId && a.PipelineId is not null).OrderByDescending(a => a.Id).FirstOrDefault()?.PipelineId;

        private string? MontarUrl(string? caminho, long? pipelineId) => LinkDaPipeline.Montar(gitlab, caminho, pipelineId);
    }
}
