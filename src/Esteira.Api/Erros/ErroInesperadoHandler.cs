using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Esteira.Domain.Common.Resultados;

namespace Esteira.Api.Erros
{
    // ADR-0003: só o inesperado vira Problem Details (RFC 9457). O corpo nunca leva a mensagem nem o
    // stacktrace da exception, em nenhum ambiente; quem investiga acha a exception no log pelo traceId.
    public sealed class ErroInesperadoHandler(
        IProblemDetailsService problemDetails,
        ILogger<ErroInesperadoHandler> logger) : IExceptionHandler
    {
        public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            // O PostgreSQL não guarda o caractere nulo. Isso é entrada inválida (400), venha na busca, na rota ou no
            // corpo, e é tratado num lugar só em vez de em cada campo de cada rota.
            if (TemCaractereRecusado(exception))
            {
                logger.LogInformation("{Metodo} {Rota} recusada: texto com caractere que o banco não aceita", httpContext.Request.Method, httpContext.Request.Path);
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                await httpContext.Response.WriteAsJsonAsync(RespostaDeErro.De([CaractereInvalido]), cancellationToken);
                return true;
            }

            var traceId = Activity.Current?.Id ?? httpContext.TraceIdentifier;

            logger.LogError(exception, "{Metodo} {Rota} falhou com erro inesperado (traceId {TraceId})",
                httpContext.Request.Method, httpContext.Request.Path, traceId);

            var problema = new ProblemDetails
            {
                Type = "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                Title = "Erro inesperado",
                Status = StatusCodes.Status500InternalServerError
            };
            problema.Extensions["traceId"] = traceId;

            httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

            var escrito = await problemDetails.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = problema,
                Exception = exception
            });

            // Cliente que não aceita JSON (Accept: text/html) ainda recebe o mesmo corpo, nunca a página de erro.
            if (!escrito)
                await httpContext.Response.WriteAsJsonAsync(problema, options: null, "application/problem+json", cancellationToken);

            return true;
        }

        private static readonly Erro CaractereInvalido =
            new("requisicao.caractere-invalido", "O texto tem um caractere que não é aceito.", TipoErro.Validation);

        // 22021: byte nulo em texto. 22P05: o mesmo caractere dentro de um JSON (jsonb). A gravação traz a exceção por dentro.
        private static bool TemCaractereRecusado(Exception? exception)
        {
            for (; exception is not null; exception = exception.InnerException)
                if (exception is PostgresException { SqlState: PostgresErrorCodes.CharacterNotInRepertoire or PostgresErrorCodes.UntranslatableCharacter })
                    return true;
            return false;
        }
    }
}
