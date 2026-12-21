using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.AcL.GitLab;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;

namespace Esteira.Application.Tests.Aplicacoes
{
    // E8.3 (critério 2): criar a issue de limpeza no workspace pela porta IGitLab. Só o formato da chamada e o mapeamento de status.
    [Trait("Fatia", "E8")]
    public class GitLabHttpCriarIssueE8Tests
    {
        private const string Token = "glpat-BOT-SEGREDO-123";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class HandlerFalso(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            public List<HttpRequestMessage> Pedidos { get; } = [];
            public List<string> Corpos { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Pedidos.Add(request);
                Corpos.Add(request.Content is null ? string.Empty : request.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult());
                return Task.FromResult(responder(request));
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string corpo)
            => new(status) { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };

        private static (GitLabHttp Gitlab, HandlerFalso Handler, FakeLogger<GitLabHttp> Log) Criar(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            var handler = new HandlerFalso(responder);
            var opcoes = new GitLabOptions();
            opcoes.Bots["valuto"] = new GitLabBotOptions { Token = Token };
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://gitlab.exemplo/") };
            var log = new FakeLogger<GitLabHttp>();
            return (new GitLabHttp(http, Options.Create(opcoes), log), handler, log);
        }

        [Fact, DisplayName("2: CriarIssue 201: POST em /issues do workspace com título, descrição e labels, devolve o iid")]
        public async Task Cria()
        {
            var (gitlab, handler, _) = Criar(_ => Json(HttpStatusCode.Created, """{"id":900,"iid":42}"""));

            var r = await gitlab.CriarIssueAsync("valuto", 10, "Limpeza da Fatia B3", "motivo", ["ready-for-human"], Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(42);
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Post);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/issues");
            pedido.Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be(Token);
            using var corpo = JsonDocument.Parse(handler.Corpos.Single());
            corpo.RootElement.GetProperty("title").GetString().Should().Be("Limpeza da Fatia B3");
            corpo.RootElement.GetProperty("description").GetString().Should().Be("motivo");
            corpo.RootElement.GetProperty("labels").GetString().Should().Be("ready-for-human");
        }

        [Theory, DisplayName("2/3: CriarIssue: 401/403 viram gitlab.sem-permissao; o resto, gitlab.indisponivel; o token nunca vai para o erro")]
        [InlineData(HttpStatusCode.Unauthorized, "gitlab.sem-permissao")]
        [InlineData(HttpStatusCode.Forbidden, "gitlab.sem-permissao")]
        [InlineData(HttpStatusCode.NotFound, "gitlab.indisponivel")]
        [InlineData(HttpStatusCode.InternalServerError, "gitlab.indisponivel")]
        public async Task Falha(HttpStatusCode status, string codigo)
        {
            var (gitlab, _, _) = Criar(_ => Json(status, "{}"));

            var r = await gitlab.CriarIssueAsync("valuto", 10, "t", "d", ["ready-for-human"], Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be(codigo);
            r.Errors[0].Message.Should().NotContain(Token);
        }
    }
}
