using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // Persistido como texto (agente / humano).
    public enum ExecutorDoHotfix { Agente, Humano }

    // E3c (ADR-0027): o pedido de hotfix feito pela Esteira. A issue é única por Aplicação (índice no banco).
    public sealed class PedidoDeHotfixEntity : AggregateRoot
    {
        public const int MotivoMaximo = 200;
        public const int MotivoDaAprovacaoMinimo = 10;
        public const int MotivoDaAprovacaoMaximo = 2000;

        private PedidoDeHotfixEntity() { }

        public long AplicacaoId { get; private set; }
        public long ProjetoId { get; private set; }
        public long IssueNumero { get; private set; }
        public string Motivo { get; private set; } = default!;
        public ExecutorDoHotfix Executor { get; private set; }
        public long PedidoPorPessoaId { get; private set; }
        public DateTime PedidoEm { get; private set; }

        // E3c.4: quem pediu não aprova a MR; o MOR que pediu aprova como autoaprovação (devolve true), com motivo obrigatório.
        // Ordem: quem pediu (403), depois o motivo. Mesmo tamanho do motivo das aprovações do Fluxo.
        public Result<bool> ValidarAprovacao(PessoaEntity pessoa, bool ehMor, string? motivo)
        {
            Guard.AgainstNull(pessoa, nameof(pessoa));
            var propria = pessoa.Id == PedidoPorPessoaId;
            if (propria && !ehMor)
                return new Erro("hotfix.quem-pediu-nao-aprova", "Quem pediu o hotfix não aprova a MR dele.", TipoErro.Forbidden);

            var vazio = string.IsNullOrWhiteSpace(motivo);
            if (vazio ? propria || motivo is not null : motivo!.Length is < MotivoDaAprovacaoMinimo or > MotivoDaAprovacaoMaximo)
                return new Erro("hotfix.motivo-da-aprovacao-invalido",
                    "O motivo deve ter de 10 a 2000 caracteres (obrigatório na autoaprovação).", TipoErro.Validation);

            return Result<bool>.Sucesso(propria);
        }

        // O que se confere antes de existir issue (E3c.2): motivo e Projeto. Devolve o motivo aparado.
        public static Result<string> ValidarPedido(AplicacaoEntity aplicacao, ProjetoEntity projeto, string? motivo)
        {
            var texto = (motivo ?? string.Empty).Trim();
            // Uma linha só: caractere de controle e os separadores de linha do Unicode ficam de fora (o motivo vira título de issue).
            if (texto.Length is 0 or > MotivoMaximo || texto.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                return new Erro("hotfix.motivo-invalido", "O motivo do hotfix deve ter de 1 a 200 caracteres, em uma linha.", TipoErro.Validation);

            // ADR-0025: o Projeto da própria Esteira não passa por Entrega, então não recebe hotfix por aqui.
            if (projeto.AplicacaoId != aplicacao.Id || !projeto.Ativo || projeto.DaPropriaEsteira)
                return new Erro("hotfix.projeto-invalido", "O Projeto não pertence à Aplicação ou está inativo.", TipoErro.Validation);

            return Result<string>.Sucesso(texto);
        }

        public static Result<PedidoDeHotfixEntity> Criar(
            AplicacaoEntity aplicacao, ProjetoEntity projeto, long issueNumero, string? motivo, ExecutorDoHotfix executor, PessoaEntity pessoa, DateTime em)
        {
            Guard.AgainstNull(aplicacao, nameof(aplicacao));
            Guard.AgainstNull(projeto, nameof(projeto));
            Guard.AgainstNull(pessoa, nameof(pessoa));
            Guard.AgainstInvalidEnum<ExecutorDoHotfix>(executor, nameof(executor));
            if (issueNumero <= 0)
                throw new ArgumentOutOfRangeException(nameof(issueNumero), "O número da issue precisa ser positivo.");

            var texto = ValidarPedido(aplicacao, projeto, motivo);
            if (!texto.IsSuccess)
                return Result<PedidoDeHotfixEntity>.Falha([.. texto.Errors]);

            return Result<PedidoDeHotfixEntity>.Sucesso(new PedidoDeHotfixEntity
            {
                AplicacaoId = aplicacao.Id,
                ProjetoId = projeto.Id,
                IssueNumero = issueNumero,
                Motivo = texto.Value,
                Executor = executor,
                PedidoPorPessoaId = pessoa.Id,
                PedidoEm = em
            });
        }
    }

    // Escrita e consulta do pedido (EsteiraContext). O SaveChanges é do IUnitOfWork.
    public interface IPedidoDeHotfixRepositorio
    {
        Task AdicionarAsync(PedidoDeHotfixEntity pedido, CancellationToken cancellationToken = default);

        Task<PedidoDeHotfixEntity?> ObterAsync(long aplicacaoId, long issueNumero, CancellationToken cancellationToken = default);

        // PublicId da Entrega que ocupa o pedido (não cancelada e não superada); nulo = o pedido aceita nova abertura.
        Task<Guid?> ObterEntregaDoPedidoAsync(long pedidoId, CancellationToken cancellationToken = default);

        // O pedido já virou uma Entrega concluída (encerrada sem ser por Superada): um novo pedido igual é outro hotfix.
        Task<bool> EntregaConcluidaDoPedidoAsync(long pedidoId, CancellationToken cancellationToken = default);

        // E3c.6: Id da Pessoa que pediu o hotfix (quem pediu não aprova o QA nem o HML); nulo = pedido inexistente.
        Task<long?> ObterQuemPediuAsync(long pedidoId, CancellationToken cancellationToken = default);
    }
}
