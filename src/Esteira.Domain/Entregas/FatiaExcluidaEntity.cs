using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Entregas
{
    // E8 (spec 13, "Dados"): uma linha por Aplicação e Fatia excluída enquanto Pronta para Entrega (a LiberacaoDaFatia exige Entrega de
    // origem, a Pronta não tem). A unicidade AplicacaoId+CodigoFatia é o índice único do banco; nunca é desfeita.
    public sealed class FatiaExcluidaEntity : EntityBase
    {
        private FatiaExcluidaEntity() { }

        public long AplicacaoId { get; private set; }
        public string CodigoFatia { get; private set; } = default!;
        public bool SemFlag { get; private set; }
        public long? IssueDeLimpezaNumero { get; private set; }
        public DateTime ExcluidaEm { get; private set; }
        public string ExcluidaPorSub { get; private set; } = default!;
        public string ExcluidaPorNome { get; private set; } = default!;
        public string MotivoExclusao { get; private set; } = default!;

        // Grava tudo de uma vez. A conferência de papel, de flag conhecido e de "fora de Fluxo aberto" é do handler (E8.2);
        // aqui moram o motivo e a forma da linha.
        public static Result<FatiaExcluidaEntity> Excluir(long aplicacaoId, string codigoFatia, bool semFlag, string sub, string nome, string motivo, DateTime em)
        {
            Guard.AgainstNullOrWhiteSpace(codigoFatia, nameof(codigoFatia));
            Guard.AgainstNullOrWhiteSpace(sub, nameof(sub));

            var texto = motivo?.Trim();
            if (string.IsNullOrEmpty(texto) || texto.Length < 10 || texto.Length > 2000)
                return Result<FatiaExcluidaEntity>.Falha(new Erro("exclusao.motivo-invalido", "O motivo da exclusão deve ter de 10 a 2000 caracteres.", TipoErro.Validation));

            return Result<FatiaExcluidaEntity>.Sucesso(new FatiaExcluidaEntity
            {
                AplicacaoId = aplicacaoId,
                CodigoFatia = codigoFatia.Trim().ToUpperInvariant(),
                SemFlag = semFlag,
                ExcluidaEm = em,
                ExcluidaPorSub = sub,
                ExcluidaPorNome = nome,
                MotivoExclusao = texto
            });
        }

        // O número da issue de limpeza é gravado uma vez (nulo se o GitLab falhou); repetir o mesmo número é idempotente.
        public Result RegistrarIssueDeLimpeza(long numero)
        {
            if (IssueDeLimpezaNumero is null)
            {
                IssueDeLimpezaNumero = numero;
                return Result.Sucesso();
            }

            return IssueDeLimpezaNumero == numero
                ? Result.Sucesso()
                : Result.Falha(new Erro("exclusao.issue-ja-registrada", $"A Fatia {CodigoFatia} já tem a issue de limpeza #{IssueDeLimpezaNumero}.", TipoErro.Conflict));
        }

        // ADR-0025: só a Fatia sem flag trava a Abertura (o código vai em todo Artefato) e só até a linha <código>-L ficar feito no mapa.
        public bool BloqueiaAbertura(bool limpezaFeita) => SemFlag && !limpezaFeita;
    }
}
