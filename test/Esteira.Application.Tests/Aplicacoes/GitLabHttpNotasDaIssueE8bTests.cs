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
    // E8b.4: ler e criar notas numa issue do workspace pela porta IGitLab (lembrete de limpeza). Formato da chamada, paginação e erros.
    [Trait("Fatia", "E8b")]
    public class GitLabHttpNotasDaIssueE8bTests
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

        private static HttpResponseMessage Json(HttpStatusCode status, string corpo, string? proxima = null)
        {
            var mensagem = new HttpResponseMessage(status) { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
            if (proxima is not null)
                mensagem.Headers.Add("X-Next-Page", proxima);
            return mensagem;
        }

        private static (GitLabHttp Gitlab, HandlerFalso Handler) Criar(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            var handler = new HandlerFalso(responder);
            var opcoes = new GitLabOptions();
            opcoes.Bots["valuto"] = new GitLabBotOptions { Token = Token };
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://gitlab.exemplo/") };
            return (new GitLabHttp(http, Options.Create(opcoes), new FakeLogger<GitLabHttp>()), handler);
        }

        [Fact, DisplayName("ListarNotasDaIssue 200: GET /issues/<iid>/notes com o token do bot, devolve o corpo de cada nota")]
        public async Task ListaNotas()
        {
            var (gitlab, handler) = Criar(_ => Json(HttpStatusCode.OK, """[{"body":"a"},{"body":"<!-- esteira-limpeza:B3:2026-W52 -->"}]"""));

            var r = await gitlab.ListarNotasDaIssueAsync("valuto", 10, 41, Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Equal("a", "<!-- esteira-limpeza:B3:2026-W52 -->");
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Get);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/issues/41/notes");
            pedido.Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be(Token);
        }

        [Fact, DisplayName("ListarNotasDaIssue: segue o X-Next-Page e junta as páginas")]
        public async Task ListaNotasPaginado()
        {
            var (gitlab, _) = Criar(p => p.RequestUri!.Query.Contains("page=2")
                ? Json(HttpStatusCode.OK, """[{"body":"segunda"}]""")
                : Json(HttpStatusCode.OK, """[{"body":"primeira"}]""", "2"));

            var r = await gitlab.ListarNotasDaIssueAsync("valuto", 10, 41, Ct);

            r.Value.Should().Equal("primeira", "segunda");
        }

        [Theory, DisplayName("ListarNotasDaIssue e ComentarIssue: 404 vira gitlab.issue-nao-encontrada, 401/403 gitlab.sem-permissao, o resto gitlab.indisponivel")]
        [InlineData(HttpStatusCode.NotFound, "gitlab.issue-nao-encontrada")]
        [InlineData(HttpStatusCode.Unauthorized, "gitlab.sem-permissao")]
        [InlineData(HttpStatusCode.Forbidden, "gitlab.sem-permissao")]
        [InlineData(HttpStatusCode.InternalServerError, "gitlab.indisponivel")]
        public async Task Erros(HttpStatusCode status, string codigo)
        {
            var (gitlab, _) = Criar(_ => Json(status, "{}"));

            (await gitlab.ListarNotasDaIssueAsync("valuto", 10, 41, Ct)).Errors.Should().ContainSingle().Which.Code.Should().Be(codigo);
            (await gitlab.ComentarIssueAsync("valuto", 10, 41, "oi", Ct)).Errors.Should().ContainSingle().Which.Code.Should().Be(codigo);
        }

        [Fact, DisplayName("ComentarIssue 201: POST /issues/<iid>/notes com o corpo, devolve o id da nota")]
        public async Task Comenta()
        {
            var (gitlab, handler) = Criar(_ => Json(HttpStatusCode.Created, """{"id":777}"""));

            var r = await gitlab.ComentarIssueAsync("valuto", 10, 41, "texto <!-- m -->", Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(777);
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Post);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/issues/41/notes");
            using var corpo = JsonDocument.Parse(handler.Corpos.Single());
            corpo.RootElement.GetProperty("body").GetString().Should().Be("texto <!-- m -->");
        }
    }
}
