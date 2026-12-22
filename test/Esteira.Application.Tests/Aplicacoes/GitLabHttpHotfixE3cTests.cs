using System.ComponentModel;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Esteira.AcL.GitLab;
using Esteira.Application.Interfaces.Integracoes;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;

namespace Esteira.Application.Tests.Aplicacoes
{
    // E3c.5 (critério 17): o SHA do merge da MR e a pergunta "este SHA contém o merge?". GitLab falso.
    [Trait("Fatia", "E3c")]
    public class GitLabHttpHotfixE3cTests
    {
        private const string Merge = "2222222222222222222222222222222222222222";
        private const string Verde = "1111111111111111111111111111111111111111";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class HandlerFalso(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
        {
            public List<HttpRequestMessage> Pedidos { get; } = [];

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Pedidos.Add(request);
                return Task.FromResult(responder(request));
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string corpo)
            => new(status) { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };

        private static (GitLabHttp Gitlab, HandlerFalso Handler) Criar(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            var handler = new HandlerFalso(responder);
            var opcoes = new GitLabOptions();
            opcoes.Bots["valuto"] = new GitLabBotOptions { Token = "glpat-BOT-SEGREDO-123" };
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://gitlab.exemplo/") };
            return (new GitLabHttp(http, Options.Create(opcoes), new FakeLogger<GitLabHttp>()), handler);
        }

        [Theory, DisplayName("ObterMergeRequest: o SHA do merge vem de merge_commit_sha, ou de squash_commit_sha, ou (fast-forward, MR merged) da cabeça da MR")]
        [InlineData("\"merge_commit_sha\":\"" + Merge + "\"", Merge)]
        [InlineData("\"merge_commit_sha\":null,\"squash_commit_sha\":\"" + Verde + "\"", Verde)]
        [InlineData("\"merge_commit_sha\":null", "abc")]
        public async Task ShaDoMerge(string campos, string? esperado)
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, $$"""{"iid":9,"state":"merged","source_branch":"hotfix/x","sha":"abc",{{campos}}}"""));

            var r = await gitlab.ObterMergeRequestAsync("valuto", 10, 9, Ct);

            r.Value.ShaDoMerge.Should().Be(esperado);
        }

        [Fact, DisplayName("ObterMergeRequest: MR ainda aberta, sem merge_commit_sha, não tem SHA do merge")]
        public async Task ShaDoMergeNuloComMrAberta()
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, """{"iid":9,"state":"opened","source_branch":"hotfix/x","sha":"abc","merge_commit_sha":null}"""));

            var r = await gitlab.ObterMergeRequestAsync("valuto", 10, 9, Ct);

            r.Value.ShaDoMerge.Should().BeNull();
        }

        [Theory, DisplayName("ContemCommit: GET merge_base dos dois SHAs; contém quando a base é o próprio commit")]
        [InlineData(Merge, true)]
        [InlineData(Verde, false)]
        public async Task Contem(string base_, bool esperado)
        {
            var (gitlab, handler) = Criar(_ => Json(HttpStatusCode.OK, $$"""{"id":"{{base_}}"}"""));

            var r = await ((IHistoricoDoGitLab)gitlab).ContemCommitAsync("valuto", 10, Merge, Verde, Ct);

            r.Value.Should().Be(esperado);
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/repository/merge_base");
            Uri.UnescapeDataString(pedido.RequestUri.Query).Should().Be($"?refs[]={Merge}&refs[]={Verde}");
        }

        [Fact, DisplayName("ContemCommit: 404 (sem base comum) é 'não contém'; 500 é falha")]
        public async Task SemBase()
        {
            var (semBase, _) = Criar(_ => Json(HttpStatusCode.NotFound, "{}"));
            (await ((IHistoricoDoGitLab)semBase).ContemCommitAsync("valuto", 10, Merge, Verde, Ct)).Value.Should().BeFalse();

            var (quebrado, _) = Criar(_ => Json(HttpStatusCode.InternalServerError, "{}"));
            (await ((IHistoricoDoGitLab)quebrado).ContemCommitAsync("valuto", 10, Merge, Verde, Ct)).IsSuccess.Should().BeFalse();
        }
    }
}
