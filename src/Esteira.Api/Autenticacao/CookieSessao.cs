namespace Esteira.Api.Autenticacao
{
    public static class CookieSessao
    {
        private const string Sessao = "esteira_session";

        // Cookie curto que amarra um login em andamento ao navegador que o iniciou (guarda o `state`).
        private const string Login = "esteira_login";
        public const string CaminhoDoLogin = "/api/v1/auth";

        // Com HTTPS os nomes levam prefixo (X5): `__Host-` prende a sessão a este host (Secure, Path=/, sem Domain); o do
        // login tem Path próprio, que o `__Host-` não permite, e usa `__Secure-`. Quem grava, lê e apaga pede o nome aqui.
        public static string NomeDaSessao(bool requerHttps) => requerHttps ? $"__Host-{Sessao}" : Sessao;

        public static string NomeDoLogin(bool requerHttps) => requerHttps ? $"__Secure-{Login}" : Login;

        public static CookieOptions Opcoes(bool requerHttps) => new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = requerHttps,
            Path = "/"
        };

        // Lax, não Strict: o callback chega de uma navegação vinda do Keycloak (outro site) e precisa do cookie.
        // Só vai para /api/v1/auth e vive o mesmo que o contexto de login no Redis (5 min).
        public static CookieOptions OpcoesDoLogin(bool requerHttps) => new()
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            Secure = requerHttps,
            Path = CaminhoDoLogin,
            MaxAge = TimeSpan.FromMinutes(5)
        };
    }
}
