using System.Text.RegularExpressions;
using Esteira.Domain.Common.Base;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Common.Validations;

namespace Esteira.Domain.Aplicacoes
{
    public sealed class DestinoEntity : EntityBase
    {
        private static readonly string[] IndiciosDeSegredo =
            ["PASSWORD", "SENHA", "SECRET", "TOKEN", "KEY", "CREDENTIAL", "PWD", "PASSWD", "AUTH", "BEARER", "PRIVATE", "COOKIE", "CERT"];

        // Valor com cara de segredo. Tempo limite curto: entrada hostil não pode travar a validação (ReDoS).
        private static readonly TimeSpan TempoLimiteRegex = TimeSpan.FromMilliseconds(100);
        private const RegexOptions OpcoesRegex = RegexOptions.Compiled | RegexOptions.CultureInvariant;

        private static readonly Regex[] PadroesDeSegredoNoValor =
        [
            new(@"://[^/\s:@]+:[^/\s@]+@", OpcoesRegex, TempoLimiteRegex),                              // usuario:senha@
            new(@"eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+", OpcoesRegex, TempoLimiteRegex),  // JWT
            new(@"glpat-[A-Za-z0-9_-]{20,}", OpcoesRegex, TempoLimiteRegex),
            new(@"gh[pos]_[A-Za-z0-9]{20,}", OpcoesRegex, TempoLimiteRegex),
            new(@"AKIA[0-9A-Z]{16}", OpcoesRegex, TempoLimiteRegex),
            new(@"xox[bp]-[A-Za-z0-9-]+", OpcoesRegex, TempoLimiteRegex),
            new(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", OpcoesRegex, TempoLimiteRegex)
        ];

        // A1b: limites de tamanho (Nome também vira HasMaxLength na coluna; a configuração é jsonb e só o domínio limita).
        public const int MaxNome = 100;
        public const int MaxChavesConfiguracao = 30;
        public const int MaxChave = 64;
        public const int MaxValor = 512;
        public const int OrdemMinima = 0;
        public const int OrdemMaxima = 1000;

        private DestinoEntity() { }

        public long ProjetoId { get; private set; }
        public AmbienteDeploy Ambiente { get; private set; }
        public string Nome { get; private set; } = default!;
        // Chave -> valor, não secreto (critério 10: chave ou valor com cara de segredo é recusado). Persistido em jsonb.
        public Dictionary<string, string> Configuracao { get; private set; } = new();
        public int Ordem { get; private set; }

        public static Result<DestinoEntity> Criar(long projetoId, AmbienteDeploy ambiente, string nome, IDictionary<string, string> configuracao, int ordem)
        {
            Guard.AgainstInvalidEnum<AmbienteDeploy>(ambiente, nameof(ambiente));
            Guard.AgainstNull(configuracao, nameof(configuracao));

            var erro = Validar(nome, configuracao, ordem);
            if (erro is not null)
                return erro;

            return Result<DestinoEntity>.Sucesso(new DestinoEntity
            {
                ProjetoId = projetoId,
                Ambiente = ambiente,
                Nome = nome.Trim(),
                Configuracao = new Dictionary<string, string>(configuracao),
                Ordem = ordem
            });
        }

        public Result Alterar(string nome, IDictionary<string, string> configuracao, int ordem)
        {
            Guard.AgainstNull(configuracao, nameof(configuracao));

            var erro = Validar(nome, configuracao, ordem);
            if (erro is not null)
                return Result.Falha(erro);

            Nome = nome.Trim();
            Configuracao = new Dictionary<string, string>(configuracao);
            Ordem = ordem;
            return Result.Sucesso();
        }

        // A mensagem cita só o nome da chave, nunca o valor.
        private static Erro? Validar(string? nome, IDictionary<string, string> configuracao, int ordem)
        {
            if (string.IsNullOrWhiteSpace(nome))
                return new Erro("destino.nome-obrigatorio", "Informe o nome do Destino.", TipoErro.Validation);
            if (nome.Trim().Length > MaxNome)
                return new Erro("destino.nome-grande", $"O nome do Destino aceita até {MaxNome} caracteres.", TipoErro.Validation);

            var grande = ConfiguracaoGrande(configuracao, ordem);
            if (grande is not null)
                return grande;

            var chave = configuracao.Keys.Order(StringComparer.Ordinal)
                .FirstOrDefault(k => IndiciosDeSegredo.Any(i => k.Contains(i, StringComparison.OrdinalIgnoreCase))
                    || ValorComCaraDeSegredo(configuracao[k]));
            if (chave is not null)
                return new Erro(
                    "destino.configuracao-com-segredo",
                    $"A chave \"{chave}\" parece guardar segredo. A Esteira não guarda segredo: cadastre-o como variável no GitLab e tire a chave da configuração.",
                    TipoErro.Validation);

            return null;
        }

        private static Erro? ConfiguracaoGrande(IDictionary<string, string> configuracao, int ordem)
        {
            string? motivo = null;
            if (ordem < OrdemMinima || ordem > OrdemMaxima)
                motivo = $"A ordem deve ficar entre {OrdemMinima} e {OrdemMaxima}.";
            else if (configuracao.Count > MaxChavesConfiguracao)
                motivo = $"A configuração aceita até {MaxChavesConfiguracao} chaves.";
            else if (configuracao.Keys.Any(k => k.Length > MaxChave))
                motivo = $"O nome de cada chave aceita até {MaxChave} caracteres.";
            else if (configuracao.Values.Any(v => (v?.Length ?? 0) > MaxValor))
                motivo = $"Cada valor aceita até {MaxValor} caracteres.";

            return motivo is null ? null : new Erro("destino.configuracao-grande", motivo, TipoErro.Validation);
        }

        // Estouro do tempo limite conta como segredo (fail-closed).
        private static bool ValorComCaraDeSegredo(string? valor)
        {
            if (string.IsNullOrEmpty(valor))
                return false;
            try
            {
                return PadroesDeSegredoNoValor.Any(r => r.IsMatch(valor));
            }
            catch (RegexMatchTimeoutException)
            {
                return true;
            }
        }
    }
}
