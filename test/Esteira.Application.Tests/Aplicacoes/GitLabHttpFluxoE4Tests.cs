using System.ComponentModel;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Esteira.AcL.GitLab;
using Esteira.Domain.Common.Resultados;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;

namespace Esteira.Application.Tests.Aplicacoes
{
    // E4.2 (critérios 2 e 3): a porta IGitLab ganha o último SHA verde e a tag `fluxo/<id>` idempotente. GitLab falso.
    [Trait("Fatia", "E4")]
    public class GitLabHttpFluxoE4Tests
    {
        private const string Token = "glpat-BOT-SEGREDO-123";
        private const string Sha = "0123456789abcdef0123456789abcdef01234567";
        private const string OutroSha = "fedcba9876543210fedcba9876543210fedcba98";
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

        private static (GitLabHttp Gitlab, HandlerFalso Handler) Criar(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            var handler = new HandlerFalso(responder);
            var opcoes = new GitLabOptions();
            opcoes.Bots["valuto"] = new GitLabBotOptions { Token = Token };
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://gitlab.exemplo/") };
            return (new GitLabHttp(http, Options.Create(opcoes), new FakeLogger<GitLabHttp>()), handler);
        }

        [Fact, DisplayName("ObterUltimoShaVerde: pega a pipeline mais recente da ref, de qualquer origem e status, e devolve o SHA dela se success")]
        public async Task UltimoShaVerde_Devolve()
        {
            var (gitlab, handler) = Criar(_ => Json(HttpStatusCode.OK, $$"""[{"id":9,"sha":"{{Sha}}","status":"success"}]"""));

            var r = await gitlab.ObterUltimoShaVerdeAsync("valuto", 10, "main", Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be(Sha);
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Get);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/pipelines");
            pedido.RequestUri.Query.Should().Contain("ref=main").And.Contain("order_by=id").And.Contain("sort=desc");
            pedido.RequestUri.Query.Should().NotContain("status=").And.NotContain("source=");
            pedido.Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be(Token);
        }

        [Theory, DisplayName("ObterUltimoShaVerde: pipeline mais recente da main que não está success (falhou, cancelada, rodando) recusa, mesmo com verde mais antigo (E4.7, critério 2)")]
        [InlineData("failed")]
        [InlineData("canceled")]
        [InlineData("running")]
        [InlineData("pending")]
        [InlineData("created")]
        public async Task UltimoShaVerde_MaisRecenteNaoVerde_Recusa(string status)
        {
            // O GitLab devolve só a mais recente (per_page=1, sem filtro); o verde antigo nem entra na resposta.
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, $$"""[{"id":9,"sha":"{{Sha}}","status":"{{status}}"}]"""));

            var r = await gitlab.ObterUltimoShaVerdeAsync("valuto", 10, "main", Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("gitlab.sem-pipeline-verde");
        }

        [Theory, DisplayName("E4 review r9: a mensagem distingue pipeline da main ainda rodando (aguarde) de falhou/cancelada; o código segue gitlab.sem-pipeline-verde")]
        [InlineData("running", "rodando")]
        [InlineData("pending", "rodando")]
        [InlineData("created", "rodando")]
        [InlineData("waiting_for_resource", "rodando")]
        [InlineData("preparing", "rodando")]
        [InlineData("failed", "falhou")]
        [InlineData("canceled", "falhou")]
        public async Task UltimoShaVerde_MensagemDistingueRodandoDeFalhou(string status, string trecho)
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, $$"""[{"id":9,"sha":"{{Sha}}","status":"{{status}}"}]"""));

            var r = await gitlab.ObterUltimoShaVerdeAsync("valuto", 10, "main", Ct);

            r.Errors[0].Code.Should().Be("gitlab.sem-pipeline-verde");
            r.Errors[0].Message.Should().Contain(trecho);
            if (trecho == "rodando")
                r.Errors[0].Message.Should().ContainEquivalentOf("aguarde").And.NotContain("falhou");
            else
                r.Errors[0].Message.Should().NotContain("rodando");
        }

        [Theory, DisplayName("E4 review r10: manual é pipeline parada esperando ação humana (não falha); skipped é falha; a mensagem cita a referência pedida; o código segue o mesmo")]
        [InlineData("manual", "aguardando ação manual")]
        [InlineData("skipped", "falhou")]
        [InlineData("running", "rodando")]
        [InlineData("failed", "falhou")]
        public async Task UltimoShaVerde_ManualSkippedEReferencia(string status, string trecho)
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, $$"""[{"id":9,"sha":"{{Sha}}","status":"{{status}}"}]"""));

            var r = await gitlab.ObterUltimoShaVerdeAsync("valuto", 10, "develop", Ct);

            r.Errors[0].Code.Should().Be("gitlab.sem-pipeline-verde");
            r.Errors[0].Message.Should().Contain(trecho).And.Contain("develop").And.NotContain("main");
            if (trecho != "falhou")
                r.Errors[0].Message.Should().NotContain("falhou");
        }

        [Theory, DisplayName("E4 review r13: cada status tem o código gitlab.sem-pipeline-verde e a frase final própria (falhou: corrija; rodando/canceling/waiting_for_callback: aguarde; manual: resolva a ação manual)")]
        [InlineData("failed", "Corrija a main e abra a Entrega de novo.")]
        [InlineData("canceled", "Corrija a main e abra a Entrega de novo.")]
        [InlineData("skipped", "Corrija a main e abra a Entrega de novo.")]
        [InlineData("manual", "Resolva a ação manual pendente ou aguarde, e abra a Entrega de novo.")]
        [InlineData("running", "Aguarde a pipeline terminar e abra a Entrega de novo.")]
        [InlineData("canceling", "Aguarde a pipeline terminar e abra a Entrega de novo.")]
        [InlineData("waiting_for_callback", "Aguarde a pipeline terminar e abra a Entrega de novo.")]
        public async Task UltimoShaVerde_FraseFinalPorStatus(string status, string frase)
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, $$"""[{"id":9,"sha":"{{Sha}}","status":"{{status}}"}]"""));

            var r = await gitlab.ObterUltimoShaVerdeAsync("valuto", 10, "main", Ct);

            r.Errors[0].Code.Should().Be("gitlab.sem-pipeline-verde");
            r.Errors[0].Message.Should().EndWith(frase);
        }

        [Theory, DisplayName("E4 review r10: success sem sha, lista vazia ou sem status é sem pipeline verde (nunca sucesso com sha vazio)")]
        [InlineData("""[{"id":9,"sha":"","status":"success"}]""")]
        [InlineData("""[{"id":9,"status":"success"}]""")]
        [InlineData("""[{"id":9,"sha":"abc"}]""")]
        public async Task UltimoShaVerde_DadosIncompletos(string corpo)
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, corpo));

            var r = await gitlab.ObterUltimoShaVerdeAsync("valuto", 10, "main", Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("gitlab.sem-pipeline-verde");
        }

        [Fact, DisplayName("ObterUltimoShaVerde sem nenhuma pipeline verde: erro gitlab.sem-pipeline-verde")]
        public async Task UltimoShaVerde_SemVerde()
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, "[]"));

            var r = await gitlab.ObterUltimoShaVerdeAsync("valuto", 10, "main", Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("gitlab.sem-pipeline-verde");
        }

        [Fact, DisplayName("CriarTag 201: POST em /repository/tags com o nome e o SHA como ref")]
        public async Task CriarTag_201()
        {
            var (gitlab, handler) = Criar(_ => Json(HttpStatusCode.Created, $$$"""{"name":"fluxo/abc","commit":{"id":"{{{Sha}}}"}}"""));

            var r = await gitlab.CriarTagAsync("valuto", 10, "fluxo/abc", Sha, Ct);

            r.IsSuccess.Should().BeTrue();
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Post);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/repository/tags");
            handler.Corpos.Single().Should().Be($$"""{"tag_name":"fluxo/abc","ref":"{{Sha}}"}""");
        }

        [Fact, DisplayName("CriarTag com a tag já existente no mesmo SHA: sucesso (idempotente)")]
        public async Task CriarTag_JaNoMesmoSha()
        {
            var (gitlab, handler) = Criar(p => p.Method == HttpMethod.Post
                ? Json(HttpStatusCode.BadRequest, """{"message":"Tag fluxo/abc already exists"}""")
                : Json(HttpStatusCode.OK, $$$"""{"name":"fluxo/abc","commit":{"id":"{{{Sha}}}"}}"""));

            var r = await gitlab.CriarTagAsync("valuto", 10, "fluxo/abc", Sha, Ct);

            r.IsSuccess.Should().BeTrue();
            handler.Pedidos.Last().Method.Should().Be(HttpMethod.Get);
            handler.Pedidos.Last().RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/repository/tags/fluxo%2Fabc");
        }

        [Fact, DisplayName("CriarTag com a tag já existente em outro SHA: gitlab.tag-ja-existe")]
        public async Task CriarTag_EmOutroSha()
        {
            var (gitlab, _) = Criar(p => p.Method == HttpMethod.Post
                ? Json(HttpStatusCode.BadRequest, """{"message":"Tag fluxo/abc already exists"}""")
                : Json(HttpStatusCode.OK, $$$"""{"name":"fluxo/abc","commit":{"id":"{{{OutroSha}}}"}}"""));

            var r = await gitlab.CriarTagAsync("valuto", 10, "fluxo/abc", Sha, Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("gitlab.tag-ja-existe");
            r.Errors[0].Type.Should().Be(TipoErro.Conflict);
        }

        [Fact, DisplayName("ApagarTag 204: DELETE na tag com o nome codificado")]
        public async Task ApagarTag_204()
        {
            var (gitlab, handler) = Criar(_ => new HttpResponseMessage(HttpStatusCode.NoContent));

            var r = await gitlab.ApagarTagAsync("valuto", 10, "fluxo/abc", Ct);

            r.IsSuccess.Should().BeTrue();
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Delete);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/repository/tags/fluxo%2Fabc");
        }

        [Fact, DisplayName("ApagarTag 404: a tag já não existe, então é sucesso (idempotente)")]
        public async Task ApagarTag_404()
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.NotFound, """{"message":"404 Tag Not Found"}"""));

            var r = await gitlab.ApagarTagAsync("valuto", 10, "fluxo/abc", Ct);

            r.IsSuccess.Should().BeTrue();
        }

        [Theory, DisplayName("E4 review r15: cancelar pipeline: 404 de pipeline/409/422 são gitlab.nao-cancelavel; 404 de projeto é gitlab.projeto-nao-encontrado (definitivo); 401/403 gitlab.sem-permissao; 5xx transitório gitlab.indisponivel")]
        [InlineData(HttpStatusCode.NotFound, "{\"message\":\"404 Pipeline Not Found\"}", "gitlab.nao-cancelavel")]
        [InlineData(HttpStatusCode.NotFound, "{\"message\":\"404 Project Not Found\"}", "gitlab.projeto-nao-encontrado")]
        [InlineData(HttpStatusCode.NotFound, "{\"message\":\"404 Not Found\"}", "gitlab.nao-cancelavel")]
        [InlineData(HttpStatusCode.NotFound, "", "gitlab.nao-cancelavel")]
        [InlineData(HttpStatusCode.NotFound, "<html>404</html>", "gitlab.nao-cancelavel")]
        [InlineData(HttpStatusCode.Conflict, "{\"message\":\"segredo-do-gitlab\"}", "gitlab.nao-cancelavel")]
        [InlineData(HttpStatusCode.UnprocessableEntity, "{\"message\":\"segredo-do-gitlab\"}", "gitlab.nao-cancelavel")]
        [InlineData(HttpStatusCode.Forbidden, "{\"message\":\"segredo-do-gitlab\"}", "gitlab.sem-permissao")]
        [InlineData(HttpStatusCode.Unauthorized, "{\"message\":\"segredo-do-gitlab\"}", "gitlab.sem-permissao")]
        [InlineData(HttpStatusCode.ServiceUnavailable, "{\"message\":\"segredo-do-gitlab\"}", "gitlab.indisponivel")]
        public async Task CancelarPipeline_MapeiaOStatus(HttpStatusCode status, string corpo, string codigo)
        {
            var (gitlab, handler) = Criar(_ => Json(status, corpo));

            var r = await gitlab.CancelarPipelineAsync("valuto", 10, 77, Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be(codigo);
            r.Errors[0].Message.Should().NotContain("segredo-do-gitlab").And.NotContain("Not Found");
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Post);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/pipelines/77/cancel");
        }

        [Fact, DisplayName("E4 review r15: pipeline não cancelável não gera Warning no adaptador (o Warning único, com Ação e pipeline, é do executor); só Debug")]
        public async Task CancelarPipeline_NaoCancelavel_SemWarningNoAdaptador()
        {
            var log = new FakeLogger<GitLabHttp>();
            var opcoes = new GitLabOptions();
            opcoes.Bots["valuto"] = new GitLabBotOptions { Token = Token };
            var http = new HttpClient(new HandlerFalso(_ => Json(HttpStatusCode.Conflict, "{}"))) { BaseAddress = new Uri("https://gitlab.exemplo/") };
            var gitlab = new GitLabHttp(http, Options.Create(opcoes), log);

            (await gitlab.CancelarPipelineAsync("valuto", 10, 77, Ct)).Errors[0].Code.Should().Be("gitlab.nao-cancelavel");

            log.Collector.GetSnapshot().Should().NotContain(l => l.Level >= Microsoft.Extensions.Logging.LogLevel.Information);
        }
    }
}
