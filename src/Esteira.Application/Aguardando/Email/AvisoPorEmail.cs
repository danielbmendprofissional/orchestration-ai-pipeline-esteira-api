namespace Esteira.Application.Aguardando.Email
{
    // Resultado do aviso de uma pessoa para um item (persistido em kebab: enviado, sem-email, falhou).
    public enum ResultadoDoEnvio { Enviado, SemEmail, Falhou }

    // O envio gravado: pessoa (`sub`), id do item, resultado e tentativas. Nunca guarda corpo nem endereço.
    public sealed record EnvioDeAviso(string Sub, string ItemId, ResultadoDoEnvio Resultado, int Tentativas);

    // Pessoa com papel em alguma Aplicação; `Email` nulo ou vazio = nunca logou ou o IdP não mandou.
    public sealed record PessoaParaAviso(string Sub, string? Email);

    public interface IPessoasParaAvisoQuery
    {
        Task<IReadOnlyList<PessoaParaAviso>> ListarAsync(CancellationToken cancellationToken = default);
    }

    // Tabela de envios (única por pessoa + id do item). Escrita direta (sem UnitOfWork): a violação do índice único vira `false`, nunca exceção.
    public interface IEnvioDeAvisoRepositorio
    {
        Task<EnvioDeAviso?> ObterAsync(string sub, string itemId, CancellationToken cancellationToken = default);

        // Grava a linha ANTES do envio. `true` = esta passada é dona do envio; `false` = outra já gravou (pula).
        Task<bool> ReservarAsync(
            string sub, string itemId, string tipo, Guid aplicacaoId, ResultadoDoEnvio inicial, DateTime em, CancellationToken cancellationToken = default);

        // Gasta mais uma tentativa de uma linha `falhou`, só se ela ainda está em `tentativasAtuais`; `false` = outra passada ganhou.
        Task<bool> ReservarNovaTentativaAsync(
            string sub, string itemId, int tentativasAtuais, DateTime em, CancellationToken cancellationToken = default);

        // Devolve a tentativa gasta por `ReservarNovaTentativaAsync` quando o envio nem chegou a ser tentado (Smtp sem configuração).
        Task DevolverTentativaAsync(string sub, string itemId, int tentativasAtuais, CancellationToken cancellationToken = default);

        Task MarcarAsync(string sub, string itemId, ResultadoDoEnvio resultado, DateTime em, CancellationToken cancellationToken = default);

        // Smtp sem configuração não conta como tentativa: apaga a reserva (só se ainda for `falhou`) para a próxima passada tentar de novo.
        Task DesfazerAsync(string sub, string itemId, CancellationToken cancellationToken = default);
    }

    // Chaves da aplicação (sem segredo): `Features:E3b` (com E3, E3c e P1), `Aviso:IntervaloMinutos` (5), `Aviso:Tentativas` (3), `Esteira:UrlPublica`.
    public interface IOpcoesDoAviso
    {
        bool Ligada { get; }
        int IntervaloMinutos { get; }
        int Tentativas { get; }
        string? UrlPublica { get; }
    }

    public sealed record ResumoDaPassada(int Enviados, int SemEmail, int Falhas, bool SmtpNaoConfigurado);
}
