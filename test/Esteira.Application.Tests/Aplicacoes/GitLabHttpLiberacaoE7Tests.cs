using System.ComponentModel;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Esteira.AcL.GitLab;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;

namespace Esteira.Application.Tests.Aplicacoes
{
    // E7.3: a porta IGitLab ganha os jobs de uma pipeline e o artefato de um job (só leitura). GitLab falso.
    [Trait("Fatia", "E7")]
    public class GitLabHttpLiberacaoE7Tests
    {
        private const string Token = "glpat-BOT-SEGREDO-123";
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
            opcoes.Bots["valuto"] = new GitLabBotOptions { Token = Token };
            var http = new HttpClient(handler) { BaseAddress = new Uri("https://gitlab.exemplo/") };
            return (new GitLabHttp(http, Options.Create(opcoes), new FakeLogger<GitLabHttp>()), handler);
        }

        [Fact, DisplayName("ListarJobsDaPipeline: lê os jobs (id, nome, status) da pipeline no Projeto, com o token do bot")]
        public async Task ListarJobs_Devolve()
        {
            var (gitlab, handler) = Criar(_ => Json(HttpStatusCode.OK,
                """[{"id":71,"name":"flag","status":"success"},{"id":72,"name":"smoke","status":"failed","allow_failure":true}]"""));

            var r = await gitlab.ListarJobsDaPipelineAsync("valuto", 10, 900, Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Select(j => (j.Id, j.Nome, j.Status)).Should().Equal((71L, "flag", "success"), (72L, "smoke", "failed"));
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.Method.Should().Be(HttpMethod.Get);
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/pipelines/900/jobs");
            pedido.Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be(Token);
        }

        [Fact, DisplayName("ListarJobsDaPipeline: segue as páginas do GitLab")]
        public async Task ListarJobs_Pagina()
        {
            var (gitlab, handler) = Criar(req =>
            {
                var primeira = req.RequestUri!.Query.Contains("&page=1");
                var resposta = Json(HttpStatusCode.OK, primeira ? """[{"id":1,"name":"a","status":"success"}]""" : """[{"id":2,"name":"b","status":"success"}]""");
                if (primeira)
                    resposta.Headers.Add("X-Next-Page", "2");
                return resposta;
            });

            var r = await gitlab.ListarJobsDaPipelineAsync("valuto", 10, 900, Ct);

            r.Value.Select(j => j.Id).Should().Equal(1L, 2L);
            handler.Pedidos.Should().HaveCount(2);
        }

        [Fact, DisplayName("ListarJobsDaPipeline: 403 vira gitlab.sem-permissao e 5xx vira gitlab.indisponivel")]
        public async Task ListarJobs_Erros()
        {
            var (semPermissao, _) = Criar(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
            var (fora, _) = Criar(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

            (await semPermissao.ListarJobsDaPipelineAsync("valuto", 10, 900, Ct)).Errors[0].Code.Should().Be("gitlab.sem-permissao");
            (await fora.ListarJobsDaPipelineAsync("valuto", 10, 900, Ct)).Errors[0].Code.Should().Be("gitlab.indisponivel");
        }

        [Fact, DisplayName("ObterArtefatoDoJob: baixa o arquivo do artefato do job pelo caminho (escapado)")]
        public async Task ObterArtefato_Devolve()
        {
            var (gitlab, handler) = Criar(_ => Json(HttpStatusCode.OK, """{"Features__B2":"true"}"""));

            var r = await gitlab.ObterArtefatoDoJobAsync("valuto", 10, 71, "flags-real.json", Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be("""{"Features__B2":"true"}""");
            var pedido = handler.Pedidos.Should().ContainSingle().Subject;
            pedido.RequestUri!.AbsolutePath.Should().Be("/api/v4/projects/10/jobs/71/artifacts/flags-real.json");
            pedido.Headers.GetValues("PRIVATE-TOKEN").Should().ContainSingle().Which.Should().Be(Token);
        }

        [Fact, DisplayName("E7 review: artefato que começa com BOM UTF-8 é devolvido sem o BOM (JsonDocument.Parse não aceita U+FEFF)")]
        public async Task ObterArtefato_DescartaBom()
        {
            var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes("""{"Features__B2":"true"}""")).ToArray();
            var (gitlab, _) = Criar(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });

            var r = await gitlab.ObterArtefatoDoJobAsync("valuto", 10, 71, "flags-real.json", Ct);

            r.IsSuccess.Should().BeTrue();
            r.Value.Should().Be("""{"Features__B2":"true"}""");
            System.Text.Json.JsonDocument.Parse(r.Value).Dispose();
        }

        // Conteúdo sem Content-Length (chunked): o tamanho só aparece lendo.
        private sealed class ConteudoSemTamanho(int bytes) : HttpContent
        {
            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => await stream.WriteAsync(new byte[bytes]);

            protected override bool TryComputeLength(out long length) { length = 0; return false; }
        }

        [Fact, DisplayName("E7.5 review A2: artefato acima de 64 KB (Content-Length) é recusado sem ler o corpo: gitlab.artefato-grande")]
        public async Task ObterArtefato_GrandePeloContentLength()
        {
            var (gitlab, _) = Criar(_ => Json(HttpStatusCode.OK, new string('x', 70_000)));

            var r = await gitlab.ObterArtefatoDoJobAsync("valuto", 10, 71, "flags-real.json", Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("gitlab.artefato-grande");
        }

        [Fact, DisplayName("E7.5 review A2: artefato acima de 64 KB sem Content-Length é cortado na leitura: gitlab.artefato-grande")]
        public async Task ObterArtefato_GrandeSemContentLength()
        {
            var (gitlab, _) = Criar(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ConteudoSemTamanho(70_000) });

            var r = await gitlab.ObterArtefatoDoJobAsync("valuto", 10, 71, "flags-real.json", Ct);

            r.IsSuccess.Should().BeFalse();
            r.Errors[0].Code.Should().Be("gitlab.artefato-grande");
        }

        [Fact, DisplayName("ObterArtefatoDoJob: 404 vira gitlab.artefato-ausente; 5xx vira gitlab.indisponivel")]
        public async Task ObterArtefato_Erros()
        {
            var (ausente, _) = Criar(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
            var (fora, _) = Criar(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));

            (await ausente.ObterArtefatoDoJobAsync("valuto", 10, 71, "flags-real.json", Ct)).Errors[0].Code.Should().Be("gitlab.artefato-ausente");
            (await fora.ObterArtefatoDoJobAsync("valuto", 10, 71, "flags-real.json", Ct)).Errors[0].Code.Should().Be("gitlab.indisponivel");
        }
    }
}
