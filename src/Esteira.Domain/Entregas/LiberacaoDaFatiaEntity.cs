using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // Persistido como texto em kebab-case (aguardando, liberando, liberada, falha-ao-liberar).
    public enum EstadoLiberacao { Aguardando, Liberando, Liberada, FalhaAoLiberar }

    // E7 (spec 09-liberacao-e-flags.md, "Dados"): uma linha por Aplicação e Fatia. Nasce `aguardando` (com flag) ou `liberada`
    // (sem flag, sem pipeline) quando o último Fluxo da Fatia conclui a produção. A unicidade AplicacaoId+CodigoFatia é o índice único do banco.
    public sealed class LiberacaoDaFatiaEntity : EntityBase
    {
        private LiberacaoDaFatiaEntity() { }

        public long AplicacaoId { get; private set; }
        public string CodigoFatia { get; private set; } = default!;
        public long EntregaId { get; private set; }
        public EstadoLiberacao Estado { get; private set; }
        public bool SemFlag { get; private set; }
        public DateTime? DecididaEm { get; private set; }
        public string? DecididaPorSub { get; private set; }
        public string? DecididaPorNome { get; private set; }
        public bool Autoaprovacao { get; private set; }
        public string? MotivoAutoaprovacao { get; private set; }
        public DateTime? LiberadaEm { get; private set; }

        public static LiberacaoDaFatiaEntity Criar(long aplicacaoId, long entregaId, string codigoFatia, bool semFlag, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(codigoFatia, nameof(codigoFatia));

            return new LiberacaoDaFatiaEntity
            {
                AplicacaoId = aplicacaoId,
                EntregaId = entregaId,
                CodigoFatia = codigoFatia.Trim().ToUpperInvariant(),
                SemFlag = semFlag,
                Estado = semFlag ? EstadoLiberacao.Liberada : EstadoLiberacao.Aguardando,
                LiberadaEm = semFlag ? em : null
            };
        }
    }
}
