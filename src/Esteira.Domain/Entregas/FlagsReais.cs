using System.Text.Json;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Domain.Entregas
{
    // E7.5 (spec 09, "Leitor de divergência"): o estado real do cluster, lido do `flags-real.json` do job `flag` (o `data` do ConfigMap do Projeto:
    // `Features__<código>` = "true"/"false"). Só lê e compara; nunca grava. Flag ausente conta como desligado (como no código da aplicação).
    public static class FlagsReais
    {
        public const string CodigoInvalido = "flag.leitura-invalida";

        private static readonly string[] Prefixos = ["Features__", "Features:"];

        public static Result<IReadOnlyDictionary<string, bool>> Interpretar(string json)
        {
            var invalido = Result<IReadOnlyDictionary<string, bool>>.Falha(
                new Erro(CodigoInvalido, "O flags-real.json não é um objeto com os flags do cluster.", TipoErro.Validation));
            if (string.IsNullOrWhiteSpace(json))
                return invalido;

            try
            {
                using var documento = JsonDocument.Parse(json);
                if (documento.RootElement.ValueKind != JsonValueKind.Object)
                    return invalido;

                var flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var propriedade in documento.RootElement.EnumerateObject())
                {
                    var prefixo = Prefixos.FirstOrDefault(p => propriedade.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
                    if (prefixo is null)
                        continue;

                    var valor = propriedade.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.String when bool.TryParse(propriedade.Value.GetString(), out var b) => b,
                        _ => (bool?)null
                    };
                    if (valor is null)
                        return invalido;

                    flags[propriedade.Name[prefixo.Length..].Trim()] = valor.Value;
                }

                return Result<IReadOnlyDictionary<string, bool>>.Sucesso(flags);
            }
            catch (JsonException)
            {
                return invalido;
            }
        }

        public static ValorDoFlag Valor(IReadOnlyDictionary<string, bool> real, string codigoFatia)
            => real.TryGetValue(codigoFatia.Trim(), out var ligado) ? (ligado ? ValorDoFlag.Ligado : ValorDoFlag.Desligado) : ValorDoFlag.Ausente;

        public static bool Diverge(bool ligadoNoBanco, ValorDoFlag real) => ligadoNoBanco != (real == ValorDoFlag.Ligado);
    }
}
