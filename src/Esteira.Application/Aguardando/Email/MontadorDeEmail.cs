using System.Text;

namespace Esteira.Application.Aguardando.Email
{
    public sealed record ItemParaEmail(
        string Id, string Titulo, string Referencia, string Contexto, IReadOnlyList<string> Evidencias, string Papel);

    // Monta assunto, texto e HTML do aviso. Valor vindo do GitLab ou digitado entra no HTML só escapado; sem botão, token ou anexo.
    public static class MontadorDeEmail
    {
        public static EmailMontado Montar(ItemParaEmail item, string urlPublica)
        {
            var titulo = UmaLinha(item.Titulo);
            var referencia = UmaLinha(item.Referencia);
            var assunto = $"[Esteira] {titulo} · {referencia}";
            var link = $"{urlPublica.TrimEnd('/')}/aguardando#item={Uri.EscapeDataString(item.Id).Replace("%3A", ":")}";

            var texto = new StringBuilder();
            texto.AppendLine(titulo).AppendLine(referencia).AppendLine();
            texto.AppendLine(item.Contexto);
            if (item.Evidencias.Count > 0)
            {
                texto.AppendLine().AppendLine("Evidências:");
                foreach (var e in item.Evidencias) texto.AppendLine($"- {e}");
            }
            texto.AppendLine().AppendLine($"Papel pedido: {item.Papel}").AppendLine().AppendLine("Abra a Esteira para decidir (este e-mail não decide nada):").AppendLine(link);

            var html = new StringBuilder();
            html.Append("<h2>").Append(H(titulo)).Append("</h2><p>").Append(H(referencia)).Append("</p><p>").Append(H(item.Contexto)).Append("</p>");
            if (item.Evidencias.Count > 0)
            {
                html.Append("<p>Evidências:</p><ul>");
                foreach (var e in item.Evidencias) html.Append("<li>").Append(H(e)).Append("</li>");
                html.Append("</ul>");
            }
            html.Append("<p>Papel pedido: ").Append(H(item.Papel)).Append("</p><p>Abra a Esteira para decidir (este e-mail não decide nada): <a href=\"")
                .Append(H(link)).Append("\">").Append("Abrir na Esteira</a></p>");

            return new EmailMontado(assunto, texto.ToString(), html.ToString(), link);
        }

        // Escapa só os caracteres de marcação; acentos seguem legíveis (o HTML sai em UTF-8).
        private static string H(string valor) => valor
            .Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");

        // Cabeçalho não aceita quebra de linha (evita injeção de cabeçalho).
        private static string UmaLinha(string valor) =>
            string.Join(' ', valor.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
