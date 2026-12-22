using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Esteira.AcL.GitLab;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;

namespace Esteira.Application.Tests.Aplicacoes
{
    // X6.1: a listagem de MRs do GitLab não traz `head_pipeline`; o CI das abertas vem da leitura de cada uma.
    [Trait("Fatia", "X6")]
    public class GitLabHttpCiDaMrX6Tests
    {
        private const string Listagem = "/api/v4/projects/5/merge_requests";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class HandlerFalso(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            public ConcurrentQueue<string> Caminhos { get; } = new();

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Caminhos.Enqueue(request.RequestUri!.AbsolutePath);
                return Task.FromResult(responder(request));
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string corpo, params (string, string)[] headers)
        {
            var r = new HttpResponseMessage(status) { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
            foreach (var (k, v) in headers) r.Headers.Add(k, v);
            return r;
        }

        private static (GitLabHttp Gitlab, HandlerFalso Handler) Criar(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            var handler = new HandlerFalso(responder);
            var opcoes = new GitLabOptions();
            opcoes.Bots["valuto"] = new GitLabBotOptions { Token = "glpat-x" };
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://gitlab.exemplo/") };
            return (new GitLabHttp(http, Options.Create(opcoes), new FakeLogger<GitLabHttp>()), handler);
        }

        private static string Item(long iid, string estado, string extra = "")
            => $$"""{"iid":{{iid}},"title":"B2 — MR {{iid}}","state":"{{estado}}","source_branch":"feature/{{iid}}"{{extra}}}""";

        private static HttpResponseMessage Mr(long iid, string? status)
            => Json(HttpStatusCode.OK, Item(iid, "opened",
                status is null ? ""","head_pipeline":null""" : $$""","head_pipeline":{"status":"{{status}}"}"""));

        [Fact, DisplayName("ListarMergeRequests: o CI de cada MR aberta (de todas as páginas) vem da leitura dela; as demais não são lidas")]
        public async Task CiDasAbertas_VemDaLeituraDeCadaUma()
        {
            var (gitlab, handler) = Criar(req => req.RequestUri!.AbsolutePath switch
            {
                Listagem when req.RequestUri.Query.Contains("&page=2") => Json(HttpStatusCode.OK, $"[{Item(4, "opened")},{Item(5, "opened")}]"),
                Listagem => Json(HttpStatusCode.OK,
                    $"[{Item(1, "opened")},{Item(2, "merged")},{Item(3, "closed")}]", ("X-Next-Page", "2")),
                Listagem + "/1" => Mr(1, "success"),
                Listagem + "/4" => Mr(4, "running"),
                Listagem + "/5" => Mr(5, null),
                _ => Json(HttpStatusCode.NotFound, "{}"),
            });

            var r = await gitlab.ListarMergeRequestsAsync("valuto", 5, Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Select(m => (m.Iid, m.StatusPipeline)).Should().Equal(
                (1L, "success"), (2L, null), (3L, null), (4L, "running"), (5L, null));
            r.Value[0].Titulo.Should().Be("B2 — MR 1");
            r.Value[0].BranchOrigem.Should().Be("feature/1");
            handler.Caminhos.Where(c => c != Listagem).Should().BeEquivalentTo(Listagem + "/1", Listagem + "/4", Listagem + "/5");
        }

        [Theory, DisplayName("ListarMergeRequests: falha na leitura do CI deixa só aquela MR sem status, sem derrubar a listagem")]
        [InlineData("500")]
        [InlineData("404")]
        [InlineData("401")]
        [InlineData("rede")]
        [InlineData("timeout")]
        [InlineData("corpo")]
        public async Task FalhaNaLeituraDoCi_ContaComoSemCiVerde(string falha)
        {
            // A listagem traz um status velho: com a leitura falhando ele não vale como CI verde.
            const string verdeNaListagem = ""","head_pipeline":{"status":"success"}""";
            var (gitlab, _) = Criar(req => req.RequestUri!.AbsolutePath switch
            {
                Listagem => Json(HttpStatusCode.OK, $"[{Item(1, "opened", verdeNaListagem)},{Item(2, "opened")}]"),
                Listagem + "/2" => Mr(2, "success"),
                _ => falha switch
                {
                    "rede" => throw new HttpRequestException("sem rede"),
                    "timeout" => throw new TaskCanceledException("tempo esgotado"),
                    "corpo" => Json(HttpStatusCode.OK, "<html>proxy</html>"),
                    _ => Json((HttpStatusCode)int.Parse(falha), "{}"),
                },
            });

            var r = await gitlab.ListarMergeRequestsAsync("valuto", 5, Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Select(m => (m.Iid, m.StatusPipeline)).Should().Equal((1L, null), (2L, "success"));
        }
    }
}
