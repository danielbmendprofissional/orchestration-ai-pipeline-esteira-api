using System.Text;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Aprovacoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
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

    public sealed record ProjetoDoFluxo(long Id, Guid PublicId, string Nome, string Caminho);

    // A Entrega (com Fluxos, Fatias e Etapas) e os nomes que a resposta precisa; AplicacaoId vem de Entrega.AplicacaoId.
    public sealed record EntregaParaLeitura(
        EntregaEntity Entrega, Guid AplicacaoPublicId, string AplicacaoNome, string AbertaPorNome, IReadOnlyList<ProjetoDoFluxo> Projetos,
        OrquestracaoDaLeitura? Orquestracao = null);

    // E4.5: o que a orquestração tem sobre os Fluxos da Entrega. Fila na ordem FIFO por Projeto×Ambiente (Posicao = 1 é o próximo);
    // Ocupacoes do Projeto×Ambiente; Deploys por Etapa; PublicIds dos Fluxos citados (ocupante, quem superou, vizinhos de fila).
    public sealed record FilaDaLeitura(long ProjetoId, AmbienteDeploy Ambiente, long FluxoId, int Posicao);

    public sealed record OcupacaoDaLeitura(long ProjetoId, AmbienteDeploy Ambiente, long FluxoId);

    public sealed record DeployDaLeitura(long EtapaFluxoId, string Destino, int Ordem, EstadoDeploy Estado);

    public sealed record OrquestracaoDaLeitura(
        IReadOnlyList<FilaDaLeitura> Fila, IReadOnlyList<OcupacaoDaLeitura> Ocupacoes, IReadOnlyList<DeployDaLeitura> Deploys,
        IReadOnlyDictionary<long, Guid> PublicIdsDosFluxos, IReadOnlyDictionary<long, QaDoSuperador>? QaDosSuperadores = null);

    // E4.8: o qa de quem superou outro Fluxo (pode ser de outra Entrega): estado e se algum Deploy dele já concluiu.
    public sealed record QaDoSuperador(EstadoEtapa Estado, bool TemDeployConcluido);

    public interface IEntregaQuery
    {
        Task<EntregaParaLeitura?> ObterAsync(Guid entregaPublicId, CancellationToken cancellationToken = default);
    }

    public sealed record IdNomeDto(Guid Id, string Nome);

    public sealed record NomeDto(string Nome);

    // E4.8: FlagLigadoNoQaAteOProximoDeploy só vale na Fatia de Fluxo Superado cujo flag estava ligado no qa.
    public sealed record FatiaDaEntregaDto(string Codigo, bool ComFlag, bool FlagLigadoNoQaAteOProximoDeploy = false);

    public sealed record PuladaDto(string? Por, string? Motivo);

    // E3: decisão da Etapa (nulos sem decisão; sem flag).
    public sealed record EtapaDto(
        string Etapa, string Estado, string? CodigoFalha, PuladaDto? Pulada, string? PipelineUrl, DateTime AtualizadaEm,
        string? DecididaPor, DateTime? DecididaEm, string? MotivoDaDecisao, bool Autoaprovacao, DateTime? ConfirmadaEm,
        int Tentativas, IReadOnlyList<DeployDto> Deploys, bool PodeReexecutar);

    // E4.5: um Destino da Etapa (Deploy por Destino), na ordem de execução.
    public sealed record DeployDto(string Destino, string Estado);

    public sealed record FluxoDaEntregaDto(
        Guid Id, IdNomeDto Projeto, string TipoMudanca, string? Sha, IReadOnlyList<FatiaDaEntregaDto> Fatias, IReadOnlyList<EtapaDto> Etapas,
        PermissoesDoFluxoDto Permissoes, string Estado, int? PosicaoNaFila, Guid? OcupadoPor, Guid? SuperadoPor);

    public sealed record EntregaDto(
        Guid Id, IdNomeDto Aplicacao, NomeDto AbertaPor, DateTime AbertaEm, string Estado, string? VezDe, IReadOnlyList<FluxoDaEntregaDto> Fluxos);

    public sealed record ObterEntregaQuery(Guid Id) : IRequest<Result<EntregaDto>>;

    // `pessoas`/`usuario`/`opcoes` ausentes: sem permissões de ação (tudo false).
    public sealed class ObterEntregaHandler(
        IEntregaQuery query, IAutorizacaoAplicacao autorizacao, IUrlDoGitLab gitlab,
        IPessoaRepositorio? pessoas = null, IUsuarioAtual? usuario = null, IOpcoesDeAprovacao? opcoes = null,
        IOpcoesDaOrquestracao? orquestracao = null)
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
            var estado = entrega.Estado;
            var projetos = leitura.Projetos.ToDictionary(p => p.Id);

            var e3 = opcoes?.E3Ligada ?? false;
            var abriu = false;
            if (e3 && pessoas is not null && usuario is not null)
                abriu = (await pessoas.ObterPorSubAsync(usuario.Id, cancellationToken))?.Id == entrega.AbertaPorPessoaId;

            // E4 desligada: leitura como a da E3 (sem fila, ocupação, Deploys nem botões novos).
            var e4 = orquestracao?.E4Ligada ?? false;
            var o = e4 ? leitura.Orquestracao : null;

            var fluxos = entrega.Fluxos.Select(f =>
            {
                var projeto = projetos.GetValueOrDefault(f.ProjetoId);
                var naFila = f.Superado ? null : o?.Fila.FirstOrDefault(x => x.FluxoId == f.Id);
                var estadoDoFluxo = EstadoDoFluxo.Calcular(f, emFila: naFila is not null);
                return new FluxoDaEntregaDto(
                    f.PublicId,
                    new IdNomeDto(projeto?.PublicId ?? Guid.Empty, projeto?.Nome ?? string.Empty),
                    EnumKebab.Texto(f.TipoMudanca),
                    f.Sha,
                    f.Fatias.Select(x => new FatiaDaEntregaDto(x.CodigoFatia, x.ComFlag, x.ComFlag && FlagLigadoNoQa(o, f))).ToList(),
                    f.Etapas.OrderBy(e => e.Etapa).Select(e => new EtapaDto(
                        EnumKebab.Texto(e.Etapa),
                        EnumKebab.Texto(e.Estado),
                        e.CodigoFalha,
                        e.Estado == EstadoEtapa.Pulada ? new PuladaDto(e.PuladaPor, e.PuladaMotivo) : null,
                        MontarUrl(projeto?.Caminho, e.PipelineGitLabId),
                        e.AtualizadaEm,
                        e.DecididaPorNome,
                        e.DecididaEm,
                        e.MotivoDaDecisao,
                        e.Autoaprovacao,
                        e.ConfirmadaEm,
                        e4 ? e.TentativasDeDisparo : 0,
                        DeploysDaEtapa(o, e),
                        e4 && PermissoesDoFluxo.PodeReexecutar(f, e, acesso))).ToList(),
                    PermissoesDoFluxo.Calcular(f, acesso, abriu, e3, e4, naFilaDoHml: naFila?.Ambiente == AmbienteDeploy.Hml),
                    EnumKebab.Texto(estadoDoFluxo.Estado),
                    naFila?.Posicao,
                    OcupadoPor(o, naFila, f),
                    PublicIdDoFluxo(o, f.SuperadoPorFluxoId));
            }).ToList();

            return Result<EntregaDto>.Sucesso(new EntregaDto(
                entrega.PublicId,
                new IdNomeDto(leitura.AplicacaoPublicId, leitura.AplicacaoNome),
                new NomeDto(leitura.AbertaPorNome),
                entrega.AbertaEm,
                EnumKebab.Texto(estado.Estado),
                estado.VezDe is null ? null : EnumKebab.Texto(estado.VezDe.Value),
                fluxos));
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

        // Só o servidor monta: GitLab:Url absoluta http(s) + caminho do Projeto (cada segmento escapado) + id numérico da pipeline.
        private string? MontarUrl(string? caminho, long? pipelineId)
        {
            if (pipelineId is null || string.IsNullOrWhiteSpace(caminho))
                return null;
            if (!Uri.TryCreate(gitlab.Base, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
                return null;

            var sb = new StringBuilder(baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/'));
            foreach (var segmento in caminho.Split('/', StringSplitOptions.RemoveEmptyEntries))
                sb.Append('/').Append(Uri.EscapeDataString(segmento));
            return sb.Append("/-/pipelines/").Append(pipelineId.Value).ToString();
        }
    }
}
