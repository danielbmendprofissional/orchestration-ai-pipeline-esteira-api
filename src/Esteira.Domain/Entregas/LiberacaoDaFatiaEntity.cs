using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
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

        // A decisão da Liberação: só a Fatia com flag e aguardando vai a liberando (a pipeline aplica o flag no cluster).
        public bool PodeSerDecidida => !SemFlag && Estado == EstadoLiberacao.Aguardando;

        public Result Decidir(string sub, string nome, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));

            if (!PodeSerDecidida)
                return Result.Falha(new Erro("liberacao.fatia-invalida",
                    $"A Fatia {CodigoFatia} não está aguardando liberação ou não tem flag.", TipoErro.Failure));

            Estado = EstadoLiberacao.Liberando;
            DecididaEm = em;
            DecididaPorSub = sub;
            DecididaPorNome = nome;
            return Result.Sucesso();
        }

        // O flag foi aplicado (ou nunca precisou de pipeline): liberando -> liberada. Repetir é idempotente (reentrega do webhook).
        public Result MarcarLiberada(DateTime em)
        {
            if (Estado == EstadoLiberacao.Liberada)
                return Result.Sucesso();
            if (Estado != EstadoLiberacao.Liberando)
                return Result.Falha(new Erro("liberacao.transicao-invalida", $"A Liberação da Fatia {CodigoFatia} não pode ir de {Estado} para liberada.", TipoErro.Conflict));

            Estado = EstadoLiberacao.Liberada;
            LiberadaEm = em;
            return Result.Sucesso();
        }

        // A pipeline falhou: liberando -> falha-ao-liberar. O banco guarda a intenção; nada se desfaz sozinho. Repetir é idempotente.
        public Result MarcarFalhaAoLiberar()
        {
            if (Estado == EstadoLiberacao.FalhaAoLiberar)
                return Result.Sucesso();
            if (Estado != EstadoLiberacao.Liberando)
                return Result.Falha(new Erro("liberacao.transicao-invalida", $"A Liberação da Fatia {CodigoFatia} não pode ir de {Estado} para falha-ao-liberar.", TipoErro.Conflict));

            Estado = EstadoLiberacao.FalhaAoLiberar;
            return Result.Sucesso();
        }

        // Reexecutar: falha-ao-liberar -> liberando (nova Ação Liberar).
        public Result Reexecutar()
        {
            if (Estado != EstadoLiberacao.FalhaAoLiberar)
                return Result.Falha(new Erro("liberacao.reexecucao-invalida", $"A Fatia {CodigoFatia} não está com falha ao liberar; só se reexecuta a que falhou.", TipoErro.Conflict));

            Estado = EstadoLiberacao.Liberando;
            return Result.Sucesso();
        }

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
