using System.Text;
using System.Text.Json;
using Esteira.Api.Autenticacao;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Integration.Tests.Http
{
    // Keycloak de mentira para os testes de sessão: nenhuma chamada de rede, respostas programadas pelo teste.
    public sealed class ProvedorOidcFalso : IProvedorOidc
    {
        public const string Emissor = "https://keycloak.fake/realms/esteira";

        public static readonly EndpointsOidc Endpoints = new(
            new Uri("https://keycloak.fake/realms/esteira/protocol/openid-connect/auth"),
            new Uri("https://keycloak.fake/realms/esteira/protocol/openid-connect/token"),
            new Uri("https://keycloak.fake/realms/esteira/protocol/openid-connect/logout"), Emissor);

        private readonly List<(string Code, string Verifier, string RedirectUri)> _trocas = [];

        public IReadOnlyList<(string Code, string Verifier, string RedirectUri)> Trocas
        {
            get { lock (_trocas) return _trocas.ToArray(); }
        }

        // Padrão: o provedor recusa. Cada teste programa o que quer.
        public Func<string, Result<TokensOidc>> ResponderTroca { get; set; } =
            _ => Result<TokensOidc>.Falha(new Erro("auth.login-falhou", "recusado", TipoErro.Unauthorized));

        private readonly List<string> _renovacoes = [];

        // Refresh tokens que chegaram ao provedor, na ordem.
        public IReadOnlyList<string> Renovacoes
        {
            get { lock (_renovacoes) return _renovacoes.ToArray(); }
        }

        // Padrão: recusa como invalid_grant.
        public Func<string, Result<TokensOidc>> ResponderRenovacao { get; set; } =
            _ => Result<TokensOidc>.Falha(new Erro("auth.sessao-invalida", "recusado", TipoErro.Unauthorized));

        // Deixa a renovação demorar, para chamadas paralelas se sobreporem de verdade.
        public TimeSpan AtrasoNaRenovacao { get; set; } = TimeSpan.Zero;

        public async Task<Result<TokensOidc>> RenovarAsync(string refreshToken)
        {
            lock (_renovacoes) _renovacoes.Add(refreshToken);

            if (AtrasoNaRenovacao > TimeSpan.Zero)
                await Task.Delay(AtrasoNaRenovacao);

            return ResponderRenovacao(refreshToken);
        }

        public Task<EndpointsOidc> ObterEndpointsAsync() => Task.FromResult(Endpoints);

        public Task<Result<TokensOidc>> TrocarCodeAsync(string code, string codeVerifier, string redirectUri)
        {
            lock (_trocas) _trocas.Add((code, codeVerifier, redirectUri));
            return Task.FromResult(ResponderTroca(code));
        }

        // JWT sem assinatura: a API só lê o payload (JwtLeitor).
        public static string Jwt(object payload)
        {
            static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return $"{B64(Encoding.UTF8.GetBytes("{\"alg\":\"none\"}"))}.{B64(JsonSerializer.SerializeToUtf8Bytes(payload))}.sem-assinatura";
        }

        public static TokensOidc Tokens(string nonce, string sub = "user-1", string[]? perfis = null, int expiresIn = 300, int refreshExpiresIn = 1800)
            => new(
                Jwt(new { sub, preferred_username = "dev", name = "Dev Teste", email = "dev@esteira.local", realm_access = new { roles = perfis ?? ["mor"] } }),
                "refresh-token-secreto",
                IdToken(sub, nonce),
                expiresIn,
                refreshExpiresIn);

        // id_token como o Keycloak o emite: o callback confere `iss`, `aud` e `nonce`.
        public static string IdToken(string sub, string nonce, string iss = Emissor, object? aud = null)
            => Jwt(new { sub, nonce, iss, aud = aud ?? "esteira-api" });
    }
}
