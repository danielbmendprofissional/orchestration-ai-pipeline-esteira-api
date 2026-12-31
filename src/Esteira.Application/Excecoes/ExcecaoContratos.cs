using Esteira.Application.Common.Paginacao;
using Esteira.Domain.Analises;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Excecoes;

namespace Esteira.Application.Excecoes
{
    // Erros da Exceção (E2b, ADR-0003). Mensagens nunca levam texto de terceiro nem motivo de pessoa.
    public static class ExcecaoErros
    {
        // Inexistente e sem acesso respondem igual (não revela existência).
        public static readonly Erro NaoEncontrada = new("excecao.nao-encontrada", "Exceção não encontrada.", TipoErro.NotFound);
        public static readonly Erro SemPermissao = new("excecao.sem-permissao", "Seu papel não permite esta operação na Exceção.", TipoErro.Forbidden);
        public static readonly Erro PedidoPendenteExiste = new("excecao.pedido-pendente-existe", "Já existe um pedido pendente para este tipo de Achado na Aplicação.", TipoErro.Conflict);
        public static readonly Erro EstadoInvalido = new("excecao.estado-invalido", "A Exceção mudou de estado; recarregue e tente de novo.", TipoErro.Conflict);
        public static readonly Erro AchadoDesconhecido = new("excecao.achado-desconhecido", "A Esteira não recebeu um Achado deste tipo para a Aplicação.", TipoErro.Failure);
        public static readonly Erro GrupoInvalido = new("excecao.grupo-invalido", "O grupo deve ser pendentes, ativas, vencendo, vencidas, encerradas ou todas.", TipoErro.Validation);

        // Lote (E2b.4).
        public static readonly Erro EtapaNaoBloqueada = new("excecao.etapa-nao-bloqueada", "A Etapa não está bloqueada.", TipoErro.Conflict);
        public static readonly Erro LoteSemBloqueantes = new("excecao.lote-sem-bloqueantes", "Nenhum Achado da última pipeline excede a Política do Ambiente.", TipoErro.Failure);
        public static readonly Erro LoteGrandeDemais = new("excecao.lote-grande-demais", "O lote tem mais de 200 tipos de Achado; trate parte deles por pedido.", TipoErro.Failure);

        // 422 (regra violada pelo conteúdo do corpo), a mesma família de achado-desconhecido.
        public static Erro CorpoInvalido(string mensagem) => new("excecao.corpo-invalido", mensagem, TipoErro.Failure);
    }

    // Texto de pessoa e de terceiro (titulo, motivo): puro, nunca interpretado.
    public class ExcecaoDto
    {
        public Guid Id { get; init; }
        public Guid AplicacaoId { get; init; }
        public string AplicacaoNome { get; init; } = string.Empty;
        public string ChaveDoTipo { get; init; } = string.Empty;
        public string AchadoTitulo { get; init; } = string.Empty;
        public string AchadoFonte { get; init; } = string.Empty;
        public string? AchadoRegraId { get; init; }
        public string AchadoSeveridade { get; init; } = string.Empty;
        public string Tipo { get; init; } = string.Empty;
        public IReadOnlyList<string> Ambientes { get; init; } = [];
        public DateOnly ValidaAte { get; init; }
        public string Motivo { get; init; } = string.Empty;
        // Gravado: pendente, ativa, reprovada, revogada, cancelada ou excluida (esta não sai em lista nem contagem). `Vencida` e `Vencendo` são derivados na leitura.
        public string Estado { get; init; } = string.Empty;
        public bool Vencida { get; init; }
        public bool Vencendo { get; init; }
        public string Origem { get; init; } = string.Empty;
        public string PedidaPorNome { get; init; } = string.Empty;
        public DateTime PedidaEm { get; init; }
        public string? DecididaPorNome { get; init; }
        public DateTime? DecididaEm { get; init; }
        public string? MotivoDaDecisao { get; init; }
        public bool Autoaprovacao { get; init; }
        public string? OrdenadaPor { get; init; }
        public Guid? RenovaId { get; init; }
        public Guid? EntregaId { get; init; }
        public Guid? FluxoId { get; init; }
    }

    // Onde um Achado de mesma ChaveDoTipo aparece: Entrega, Fluxo e Etapa (até 20 por Exceção).
    public sealed class OcorrenciaDoAchadoDto
    {
        public Guid EntregaId { get; init; }
        public Guid FluxoId { get; init; }
        public string Etapa { get; init; } = string.Empty;
        public DateTime RecebidaEm { get; init; }
    }

    // Onde o Achado está no código, na última Entrega em que apareceu. Texto de terceiro.
    public sealed class LocalDoAchadoDto
    {
        public string Projeto { get; init; } = string.Empty;
        public string Arquivo { get; init; } = string.Empty;
        public int? Linha { get; init; }
        public string? Trecho { get; init; }
        public string? Descricao { get; init; }
    }

    public sealed class ExcecaoDetalheDto : ExcecaoDto
    {
        public IReadOnlyList<LocalDoAchadoDto> Locais { get; init; } = [];
        public IReadOnlyList<OcorrenciaDoAchadoDto> OndeAparece { get; init; } = [];
    }

    // Uma contagem por aba da tela (grupos).
    public sealed record ContagensDeExcecaoDto(int Pendentes, int Ativas, int Vencendo, int Vencidas, int Encerradas, int Todas);

    public static class GruposDeExcecao
    {
        public const string Pendentes = "pendentes", Ativas = "ativas", Vencendo = "vencendo", Vencidas = "vencidas", Encerradas = "encerradas", Todas = "todas";
        public const int DiasParaVencer = 14;

        public static bool Valido(string? grupo) => grupo is Pendentes or Ativas or Vencendo or Vencidas or Encerradas or Todas;
    }

    public sealed record FiltroDeExcecoes(string Grupo, Guid? AplicacaoId, string? Busca);

    // Achado como a Esteira o recebeu (a verdade do servidor): a Exceção copia estes campos, não os do corpo.
    public sealed record AchadoConhecido(string Titulo, string Fonte, string? RegraId, SeveridadeAchado Severidade);

    public sealed record OrigemDoPedido(long EntregaId, long FluxoId);

    // Escrita (EsteiraContext, com tracking). O SaveChanges é do IUnitOfWork.
    public interface IExcecaoRepositorio
    {
        Task AdicionarAsync(ExcecaoEntity excecao, CancellationToken cancellationToken = default);

        Task<ExcecaoEntity?> ObterAsync(Guid publicId, CancellationToken cancellationToken = default);
    }

    // Leitura (EsteiraReadContext, sem tracking).
    public interface IExcecaoQuery
    {
        // Só as Exceções das Aplicações em que `sub` tem papel (MOR: todas). Ordenada por validade.
        Task<Result<PaginaDto<ExcecaoDto>>> ListarAsync(
            PaginacaoDto paginacao, FiltroDeExcecoes filtro, string sub, bool ehMor, DateOnly hoje, CancellationToken cancellationToken = default);

        Task<ContagensDeExcecaoDto> ContarAsync(FiltroDeExcecoes filtro, string sub, bool ehMor, DateOnly hoje, CancellationToken cancellationToken = default);

        Task<ExcecaoDetalheDto?> ObterAsync(Guid publicId, DateOnly hoje, CancellationToken cancellationToken = default);

        // Id interno da Aplicação do registro (a autorização parte dele, nunca do corpo).
        Task<long?> AplicacaoDaExcecaoAsync(Guid publicId, CancellationToken cancellationToken = default);

        // Nulo = a Esteira nunca recebeu um Achado (não info) com esta ChaveDoTipo nesta Aplicação.
        Task<AchadoConhecido?> ObterAchadoConhecidoAsync(long aplicacaoId, string chaveDoTipo, CancellationToken cancellationToken = default);

        // Nulo = Entrega/Fluxo inexistentes ou de outra Aplicação.
        Task<OrigemDoPedido?> ResolverOrigemAsync(Guid entregaPublicId, Guid fluxoPublicId, long aplicacaoId, CancellationToken cancellationToken = default);
    }
}
