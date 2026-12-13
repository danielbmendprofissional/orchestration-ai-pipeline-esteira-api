using System.Text.RegularExpressions;
using Esteira.Domain.Entregas;

namespace Esteira.Application.Entregas.Notas
{
    // O texto de uma Nota é o primeiro parágrafo da seção `## Ideia` da spec da Fatia. Nunca lança; sem seção ou sem parágrafo, devolve nulo.
    public static class LeitorDaIdeia
    {
        private static readonly Regex Comentario = new(@"<!--.*?-->", RegexOptions.Singleline, TimeSpan.FromSeconds(1));

        public static string? PrimeiroParagrafo(string? spec)
        {
            if (string.IsNullOrWhiteSpace(spec))
                return null;

            try
            {
                var linhas = Comentario.Replace(spec, "").Replace("\r", "").Split('\n');
                var inicio = Array.FindIndex(linhas, l => l.Trim().Equals("## Ideia", StringComparison.OrdinalIgnoreCase));
                if (inicio < 0)
                    return null;

                var paragrafo = new List<string>();
                foreach (var bruta in linhas.Skip(inicio + 1))
                {
                    var linha = bruta.Trim();
                    if (linha.StartsWith("## ", StringComparison.Ordinal))
                        break;
                    if (linha.Length == 0)
                    {
                        if (paragrafo.Count > 0)
                            break;
                        continue;
                    }

                    paragrafo.Add(linha);
                }

                if (paragrafo.Count == 0)
                    return null;

                var texto = string.Join(' ', paragrafo);
                return texto.Length > NotaDeEntregaEntity.LimiteDoTexto ? texto[..NotaDeEntregaEntity.LimiteDoTexto] : texto;
            }
            catch (RegexMatchTimeoutException)
            {
                return null;
            }
        }
    }
}
