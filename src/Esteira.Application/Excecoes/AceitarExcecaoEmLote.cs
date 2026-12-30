using Esteira.Application.Analises;
using Esteira.Application.Analises;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Common.Extensions;
using Esteira.Application.Entregas.Queries.Obter;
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

namespace Esteira.Application.Excecoes
{
    // Campos anuláveis de propósito: a ausência vira `excecao.corpo-invalido` (422), não 400 genérico de binding.
    public sealed record AceitarExcecaoEmLoteCommand(
        Guid EntregaId, Guid FluxoId, string Etapa, string? OrdenadoPor, string? Motivo, DateOnly? ValidaAte,
        IReadOnlyList<string>? Ambientes = null) : IRequest<Result<ResultadoDoLote>>;

    public sealed record ResultadoDoLote(int Criadas, int JaCobertas, bool EtapaLiberada);

    public sealed record EtapaDoLote(long AplicacaoId, long FluxoId, EstadoEtapa Estado, long? EntregaId = null)
    {
        // A produção que o que o QA achou barra fica parada antes da confirmação, sem estar `bloqueada`.
        public bool ProducaoAConfirmar(EtapaDoFluxo etapa) => etapa == EtapaDoFluxo.Prd && Estado == EstadoEtapa.AguardandoAprovacao;
    }

    // Escrita/leitura do lote (EsteiraContext). A trava vale até o fim da transação aberta pelo IUnitOfWork.
    public interface ILoteDeExcecoesRepositorio
    {
        // Nulo = Entrega, Fluxo ou Etapa inexistentes (ou o Fluxo não é da Entrega).
        Task<EtapaDoLote?> LocalizarEtapaAsync(Guid entregaPublicId, Guid fluxoPublicId, EtapaDoFluxo etapa, CancellationToken cancellationToken = default);

        // Trava de transação (pg_advisory_xact_lock) por Aplicação+Ambiente: serializa os lotes que escrevem o mesmo conjunto de cobertas,
        // para que o segundo releia as vigentes já com as do primeiro e pule o que ele criou.
        Task TravarAsync(long aplicacaoId, AmbienteDeploy ambiente, CancellationToken cancellationToken = default);
    }

    // Lote (spec 04-excecoes.md): uma Exceção `ativa` por tipo de Achado bloqueante ainda não coberto. Só Publicador da Aplicação ou MOR.
    // Nada de texto de pessoa (motivo, ordenadoPor) ou de terceiro (título) vai ao log: o log leva ids e contagens.
    public sealed class AceitarExcecaoEmLoteHandler(
        IAutorizacaoAplicacao autorizacao, ILoteDeExcecoesRepositorio lote, IReavaliacaoRepositorio reavaliacao, IAplicacaoRepositorio aplicacoes,
        IExcecoesVigentesQuery vigentes, IExcecaoRepositorio repositorio, IUnitOfWork uow, IAuditoria auditoria, IUsuarioAtual usuario,
        TimeProvider relogio, IReavaliadorDeEtapas reavaliador, ILogger<AceitarExcecaoEmLoteHandler>? log = null,
        IAnaliseRepositorio? doQa = null)
        : IRequestHandler<AceitarExcecaoEmLoteCommand, Result<ResultadoDoLote>>
    {
        public async Task<Result<ResultadoDoLote>> Handle(AceitarExcecaoEmLoteCommand request, CancellationToken cancellationToken)
        {
            var em = relogio.GetUtcNow().UtcDateTime;

            // 1. Forma da ordem (nada vai ao banco antes).
            var ordem = ExcecaoEntity.ValidarOrdemDeLote(request.OrdenadoPor, request.Motivo, request.ValidaAte, em);
            if (!ordem.IsSuccess)
                return ExcecaoErros.CorpoInvalido(ordem.Errors[0].Message);

            // 2. Etapa (só qa, hml e prd têm Ambiente) e acesso: inexistente e sem papel respondem o mesmo 404.
            var alvo = AlvoDoLote.Da(request.Etapa);
            if (alvo is null)
                return EntregaErros.NaoEncontrada;
            var (etapa, ambiente) = alvo.Value;

            // Sem a lista, vale só o Ambiente da Etapa. Com ela, o da Etapa tem de estar junto (senão o lote não a liberaria).
            var ambientes = AlvoDoLote.Ambientes(request.Ambientes, ambiente);
            if (ambientes is null)
                return ExcecaoErros.CorpoInvalido("Informe os Ambientes (qa, hml, producao), incluindo o da Etapa.");

            var localizada = await lote.LocalizarEtapaAsync(request.EntregaId, request.FluxoId, etapa, cancellationToken);
            if (localizada is null)
                return EntregaErros.NaoEncontrada;
            var acesso = await autorizacao.ObterAcessoAsync(localizada.AplicacaoId, cancellationToken);
            if (!acesso.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;
            if (!acesso.Pode(OperacaoAplicacao.AceitarExcecaoEmLote))
                return ExcecaoErros.SemPermissao;
            var aConfirmar = localizada.ProducaoAConfirmar(etapa);
            if (localizada.Estado != EstadoEtapa.Bloqueada && !aConfirmar)
                return ExcecaoErros.EtapaNaoBloqueada;

            var pessoa = new PessoaDaExcecao(usuario.Id, usuario.Nome);
            var criadas = new List<ExcecaoEntity>();
            var jaCobertas = 0;

            await uow.BeginTransactionAsync();
            try
            {
                // 3. Trava, e só então relê Achados e vigentes: o lote concorrente que perdeu a corrida enxerga o do vencedor.
                // Sempre na mesma ordem, para dois lotes com Ambientes em comum não se travarem um ao outro.
                var cobertasPorAmbiente = new Dictionary<AmbienteDeploy, IReadOnlySet<string>>();
                foreach (var a in ambientes)
                {
                    await lote.TravarAsync(localizada.AplicacaoId, a, cancellationToken);
                    cobertasPorAmbiente[a] = await vigentes.ObterChavesCobertasAsync(localizada.AplicacaoId, a, cancellationToken);
                }
                var cobertas = cobertasPorAmbiente[ambiente];
                var politica = await aplicacoes.ObterPoliticaAsync(localizada.AplicacaoId, ParaPolitica(ambiente), cancellationToken);
                // Antes da confirmação não há análise da produção: o que barra é o que o QA achou (a mesma leitura do Confirmar).
                var analises = aConfirmar && doQa is not null
                    ? await doQa.ListarArtefatoDoQaAsync(localizada.FluxoId, cancellationToken)
                    : await reavaliacao.ListarAnalisesDoBloqueioAsync(localizada.FluxoId, ambiente, cancellationToken);

                var selecao = politica is null
                    ? new SelecaoDoLote([], 0)
                    : LoteDeExcecoes.Selecionar(analises, politica, cobertas);
                if (selecao.TotalDeTipos == 0)
                {
                    await uow.RollbackAsync();
                    return ExcecaoErros.LoteSemBloqueantes;
                }
                if (selecao.TotalDeTipos > LoteDeExcecoes.MaxTipos)
                {
                    await uow.RollbackAsync();
                    return ExcecaoErros.LoteGrandeDemais;
                }

                jaCobertas = selecao.JaCobertas;
                foreach (var tipo in selecao.ACriar)
                {
                    var nova = ExcecaoEntity.DoLote(new NovoLoteDeExcecao(
                        localizada.AplicacaoId, tipo.ChaveDoTipo, tipo.Titulo, tipo.Fonte, tipo.RegraId, tipo.Severidade,
                        ambientes.Where(a => !cobertasPorAmbiente[a].Contains(tipo.ChaveDoTipo)).ToList(),
                        request.ValidaAte!.Value, request.Motivo!, request.OrdenadoPor!, localizada.EntregaId, localizada.FluxoId), pessoa, em);
                    if (!nova.IsSuccess)
                    {
                        await uow.RollbackAsync();
                        return ExcecaoErros.CorpoInvalido(nova.Errors[0].Message);
                    }
                    criadas.Add(nova.Value);
                }

                foreach (var e in criadas)
                {
                    await repositorio.AdicionarAsync(e, cancellationToken);
                    auditoria.Registrar("Excecao", e.PublicId, AcaoAuditoria.Criou, null, PedirExcecaoHandler.Estado(e),
                        new DadosDoRegistro(e.AplicacaoId, CategoriaAuditoria.Excecao, Verbo: "aceitou em lote a Exceção",
                            ObjetoCodigo: e.ChaveDoTipo, Motivo: e.Motivo));
                }

                await uow.CommitAsync();
            }
            catch
            {
                await uow.RollbackAsync();
                throw;
            }

            // 4. Depois do commit: a Etapa é liberada se a Política deixa de ser excedida. Falha aqui nunca desfaz o lote.
            var liberada = false;
            if (criadas.Count > 0 || jaCobertas > 0)
            {
                try
                {
                    liberada = await reavaliador.ReavaliarAsync(localizada.AplicacaoId, ambientes, cancellationToken) > 0;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log?.LogWarning(ex, "Lote aceito na Aplicação {AplicacaoId}, mas a reavaliação das Etapas falhou", localizada.AplicacaoId);
                }
            }

            return Result<ResultadoDoLote>.Sucesso(new ResultadoDoLote(criadas.Count, jaCobertas, liberada));
        }

        private static AmbientePolitica ParaPolitica(AmbienteDeploy a) => AlvoDoLote.Politica(a);
    }

    internal static class AlvoDoLote
    {
        public static (EtapaDoFluxo, AmbienteDeploy)? Da(string etapa) => etapa switch
        {
            "qa" => (EtapaDoFluxo.Qa, AmbienteDeploy.Qa),
            "hml" => (EtapaDoFluxo.Hml, AmbienteDeploy.Hml),
            "prd" => (EtapaDoFluxo.Prd, AmbienteDeploy.Producao),
            _ => null
        };

        // Nulo = lista inválida ou sem o Ambiente da Etapa.
        public static List<AmbienteDeploy>? Ambientes(IReadOnlyList<string>? pedidos, AmbienteDeploy daEtapa)
        {
            if (pedidos is null)
                return [daEtapa];

            var lidos = new SortedSet<AmbienteDeploy>();
            foreach (var texto in pedidos)
            {
                if (!EnumKebab.TentarLer<AmbienteDeploy>(texto, out var lido) || !lidos.Add(lido))
                    return null;
            }
            return lidos.Contains(daEtapa) ? [.. lidos] : null;
        }

        public static AmbientePolitica Politica(AmbienteDeploy a) => a switch
        {
            AmbienteDeploy.Qa => AmbientePolitica.Qa,
            AmbienteDeploy.Hml => AmbientePolitica.Hml,
            _ => AmbientePolitica.Producao
        };
    }

    public sealed record ListarTiposDoLoteQuery(Guid EntregaId, Guid FluxoId, string Etapa) : IRequest<Result<IReadOnlyList<TipoDoLoteDto>>>;

    public sealed record TipoDoLoteDto(string ChaveDoTipo, string Severidade, string Titulo, string? RegraId);

    // O que o lote criaria agora: a mesma seleção do POST, sem gravar. A tela só mostra; a regra da Política fica aqui.
    public sealed class ListarTiposDoLoteHandler(
        IAutorizacaoAplicacao autorizacao, ILoteDeExcecoesRepositorio lote, IReavaliacaoRepositorio reavaliacao,
        IAplicacaoRepositorio aplicacoes, IExcecoesVigentesQuery vigentes, IAnaliseRepositorio? doQa = null)
        : IRequestHandler<ListarTiposDoLoteQuery, Result<IReadOnlyList<TipoDoLoteDto>>>
    {
        public async Task<Result<IReadOnlyList<TipoDoLoteDto>>> Handle(ListarTiposDoLoteQuery request, CancellationToken cancellationToken)
        {
            var alvo = AlvoDoLote.Da(request.Etapa);
            if (alvo is null)
                return EntregaErros.NaoEncontrada;
            var (etapa, ambiente) = alvo.Value;

            var localizada = await lote.LocalizarEtapaAsync(request.EntregaId, request.FluxoId, etapa, cancellationToken);
            if (localizada is null)
                return EntregaErros.NaoEncontrada;
            var acesso = await autorizacao.ObterAcessoAsync(localizada.AplicacaoId, cancellationToken);
            if (!acesso.Pode(OperacaoAplicacao.Ver))
                return EntregaErros.NaoEncontrada;
            if (!acesso.Pode(OperacaoAplicacao.AceitarExcecaoEmLote))
                return ExcecaoErros.SemPermissao;

            var politica = await aplicacoes.ObterPoliticaAsync(localizada.AplicacaoId, AlvoDoLote.Politica(ambiente), cancellationToken);
            if (politica is null)
                return Result<IReadOnlyList<TipoDoLoteDto>>.Sucesso([]);
            var analises = localizada.ProducaoAConfirmar(etapa) && doQa is not null
                ? await doQa.ListarArtefatoDoQaAsync(localizada.FluxoId, cancellationToken)
                : await reavaliacao.ListarAnalisesDoBloqueioAsync(localizada.FluxoId, ambiente, cancellationToken);
            var cobertas = await vigentes.ObterChavesCobertasAsync(localizada.AplicacaoId, ambiente, cancellationToken);

            return Result<IReadOnlyList<TipoDoLoteDto>>.Sucesso(LoteDeExcecoes.Selecionar(analises, politica, cobertas).ACriar
                .Select(t => new TipoDoLoteDto(t.ChaveDoTipo, EnumKebab.Texto(t.Severidade), t.Titulo, t.RegraId)).ToList());
        }
    }
}
