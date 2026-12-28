using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // E7.5 (spec 09, "Leitor de divergência"): o estado real do cluster, lido do `features.env` do overlay no repositório de deploy:
    // `Features__<código>=true|false`. Só lê e compara; nunca grava. Flag ausente conta como desligado (como no código da aplicação).
    public static class FlagsReais
    {
        public const string CodigoInvalido = "flag.leitura-invalida";

        private static readonly string[] Prefixos = ["Features__", "Features:"];

        public static Result<IReadOnlyDictionary<string, bool>> Interpretar(string conteudo)
        {
            var flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var linha in (conteudo ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (linha.StartsWith('#'))
                    continue;

                var prefixo = Prefixos.FirstOrDefault(p => linha.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                if (prefixo is null)
                    continue;

                var igual = linha.IndexOf('=');
                if (igual < 0 || !bool.TryParse(linha[(igual + 1)..].Trim(), out var ligado))
                    return Result<IReadOnlyDictionary<string, bool>>.Falha(
                        new Erro(CodigoInvalido, "O features.env tem um flag sem valor true ou false.", TipoErro.Validation));

                flags[linha[prefixo.Length..igual].Trim()] = ligado;
            }

            return Result<IReadOnlyDictionary<string, bool>>.Sucesso(flags);
        }

        public static ValorDoFlag Valor(IReadOnlyDictionary<string, bool> real, string codigoFatia)
            => real.TryGetValue(codigoFatia.Trim(), out var ligado) ? (ligado ? ValorDoFlag.Ligado : ValorDoFlag.Desligado) : ValorDoFlag.Ausente;

        public static bool Diverge(bool ligadoNoBanco, ValorDoFlag real) => ligadoNoBanco != (real == ValorDoFlag.Ligado);
    }
}
