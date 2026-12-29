namespace Esteira.Application.Aplicacoes
{
    // Mesma convenção do template-ci: domínio é o grupo do projeto e a app é o APP_NAME ou o nome sem o prefixo do domínio.
    public static class NomeDaApp
    {
        public static (string Dominio, string App) De(string caminhoDoProjeto, string? appName = null)
        {
            var partes = caminhoDoProjeto.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var nome = partes[^1];
            var dominio = partes.Length > 1 ? partes[^2] : string.Empty;

            if (!string.IsNullOrWhiteSpace(appName))
                return (dominio, appName.Trim());

            return (dominio, nome.StartsWith($"{dominio}-", StringComparison.Ordinal) ? nome[(dominio.Length + 1)..] : nome);
        }
    }
}
