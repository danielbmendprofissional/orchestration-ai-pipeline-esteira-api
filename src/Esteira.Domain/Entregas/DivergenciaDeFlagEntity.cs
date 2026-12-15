using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // Persistido como texto em kebab-case (ligado, desligado, ausente).
    public enum ValorDoFlag { Ligado, Desligado, Ausente }

    // E7 (spec 09, "Dados"): o cluster diverge do banco. No máximo uma aberta (ResolvidaEm nulo) por ProjetoId+Ambiente+CodigoFatia
    // (índice único filtrado). Nunca corrige sozinha: o humano usa Reaplicar.
    public sealed class DivergenciaDeFlagEntity : EntityBase
    {
        private DivergenciaDeFlagEntity() { }

        public long ProjetoId { get; private set; }
        public AmbienteDeploy Ambiente { get; private set; }
        public string CodigoFatia { get; private set; } = default!;
        public ValorDoFlag Esperado { get; private set; }
        public ValorDoFlag Real { get; private set; }
        public DateTime DetectadaEm { get; private set; }
        public DateTime? ResolvidaEm { get; private set; }

        public static DivergenciaDeFlagEntity Criar(long projetoId, string codigoFatia, ValorDoFlag esperado, ValorDoFlag real, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(codigoFatia, nameof(codigoFatia));

            return new DivergenciaDeFlagEntity
            {
                ProjetoId = projetoId,
                Ambiente = AmbienteDeploy.Producao,
                CodigoFatia = codigoFatia.Trim().ToUpperInvariant(),
                Esperado = esperado,
                Real = real,
                DetectadaEm = em
            };
        }

        // Idempotente: mantém a primeira data.
        public void Resolver(DateTime em) => ResolvidaEm ??= em;
    }
}
