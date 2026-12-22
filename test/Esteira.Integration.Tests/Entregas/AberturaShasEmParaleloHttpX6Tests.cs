using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // X6 (critério 10): a abertura de Entrega com mais de um Projeto pede os SHAs verdes em paralelo, com os mesmos códigos de
    // recusa e sem gravar nada na recusa (PostgreSQL real, Features:E1a + E4).
    [Trait("Fatia", "X6")]
    public sealed class AberturaShasEmParaleloHttpX6Tests : IClassFixture<ApiDeTeste>
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | Fatia | Título | Repositório | Risco | Depende de |
            |---|---|---|---|---|---|
            | feito | B2 | Primeira | api | baixo | — |
            """;

        private const string Sha = "0123456789abcdef0123456789abcdef01234567";

        // Cada pedido de SHA só responde depois que os dois chegaram; em série o primeiro desiste e a abertura falha.
        private sealed class Barreira
        {
            private readonly TaskCompletionSource _ambos = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _chegaram;
            public readonly ConcurrentDictionary<long, Erro> Erros = new();

            public async Task<Result<string>> ResponderAsync(long projetoGitLabId)
            {
                if (Interlocked.Increment(ref _chegaram) == 2)
                    _ambos.SetResult();
                if (await Task.WhenAny(_ambos.Task, Task.Delay(TimeSpan.FromSeconds(3))) != _ambos.Task)
                    return Result<string>.Falha(new Erro("teste.shas-em-serie", "Os SHAs foram pedidos um de cada vez.", TipoErro.Conflict));
                return Erros.TryGetValue(projetoGitLabId, out var erro) ? Result<string>.Falha(erro) : Result<string>.Sucesso(Sha);
            }
        }

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;
        private readonly Barreira _barreira = new();

        public AberturaShasEmParaleloHttpX6Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                foreach (var f in new[] { "A1", "E1a", "E4" })
                    b.UseSetting($"Features:{f}", "true");
                b.ConfigureTestServices(s =>
                {
                    var gitlab = Substitute.For<IGitLab>();
                    gitlab.ObterArquivoAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                        .Returns(ci => Task.FromResult(Result<string?>.Sucesso(ci.ArgAt<string>(2) == "specs/README.md" ? Mapa : null)));
                    gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                        .Returns(Task.FromResult(Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([])));
                    gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                        .Returns(Task.FromResult(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([])));
                    gitlab.ObterUltimoShaVerdeAsync(Arg.Any<string>(), Arg.Any<long>(), "main", Arg.Any<CancellationToken>())
                        .Returns(ci => _barreira.ResponderAsync(ci.ArgAt<long>(1)));
                    s.RemoveAll<IGitLab>();
                    s.AddSingleton(gitlab);
                });
            });
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private async Task<(Guid App, long AppId, ProjetoEntity P0, ProjetoEntity P1, HttpResponseMessage Resposta)> AbrirAsync(
            Action<ProjetoEntity, ProjetoEntity>? preparar = null)
        {
            var sub = $"sub-x6-{Guid.NewGuid():N}";
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            Guid appPublicId;
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
                app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
                appPublicId = app.PublicId;
                ctx.Add(PessoaEntity.Criar(sub, "Beltrana", "b@x.com", DateTime.UtcNow));
                foreach (var projeto in c.Projetos)
                    ctx.Add(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Qa).Value);
                ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.Membro));
                await ctx.SaveChangesAsync(Ct);
            }

            var (p0, p1) = (c.Projetos[0], c.Projetos[1]);
            preparar?.Invoke(p0, p1);

            var tokens = ProvedorOidcFalso.Tokens("n", sub, []);
            var sessao = Guid.NewGuid().ToString("N");
            await _api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(sessao, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));

            var cliente = _api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/aplicacoes/{appPublicId}/entregas")
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    nome = "X6",
                    fluxos = new[] { p0, p1 }.Select(p => new { projetoId = p.PublicId, tipoMudanca = "minor", fatias = new[] { "B2" } }),
                }), Encoding.UTF8, "application/json"),
            };
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            return (appPublicId, c.Aplicacao.Id, p0, p1, await cliente.SendAsync(pedido, Ct));
        }

        [Fact, DisplayName("10: os dois SHAs são pedidos em paralelo e cada Fluxo guarda o seu; a Ação disparar-fluxo nasce para cada um")]
        public async Task EmParalelo()
        {
            var (_, appId, _, _, r) = await AbrirAsync();

            r.StatusCode.Should().Be(HttpStatusCode.Created, await r.Content.ReadAsStringAsync(Ct));
            var id = Guid.Parse(r.Headers.Location!.ToString().Split('/')[^1]);
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            var entrega = await ctx.Set<EntregaEntity>().Include(e => e.Fluxos).SingleAsync(e => e.PublicId == id, Ct);
            entrega.Fluxos.Select(f => f.Sha).Should().Equal(Sha, Sha);
            (await ctx.Set<AcaoBotEntity>().CountAsync(a => a.AplicacaoId == appId && a.Tipo == TipoAcaoBot.DispararFluxo, Ct)).Should().Be(2);
        }

        [Theory, DisplayName("10: recusa de um Projeto mantém o código atual e não grava nada")]
        [InlineData("gitlab.sem-pipeline-verde", null, "entrega.main-vermelha")]
        [InlineData(null, "gitlab.sem-pipeline-verde", "entrega.main-vermelha")]
        [InlineData(null, "gitlab.indisponivel", "gitlab.indisponivel")]
        // Os dois recusam: vale o do primeiro Fluxo, como na leitura em série.
        [InlineData("gitlab.indisponivel", "gitlab.sem-pipeline-verde", "gitlab.indisponivel")]
        public async Task Recusa(string? erroDoPrimeiro, string? erroDoSegundo, string esperado)
        {
            var (_, appId, _, _, r) = await AbrirAsync((p0, p1) =>
            {
                if (erroDoPrimeiro is not null)
                    _barreira.Erros[p0.ProjetoGitLabId] = new Erro(erroDoPrimeiro, "x", TipoErro.Conflict);
                if (erroDoSegundo is not null)
                    _barreira.Erros[p1.ProjetoGitLabId] = new Erro(erroDoSegundo, "x", TipoErro.Conflict);
            });

            r.StatusCode.Should().Be(HttpStatusCode.Conflict, await r.Content.ReadAsStringAsync(Ct));
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(esperado);
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            // A Entrega do cenário (CenarioDeEntrega) é a única: a recusada não foi gravada.
            (await ctx.Set<EntregaEntity>().CountAsync(e => e.AplicacaoId == appId, Ct)).Should().Be(1);
            (await ctx.Set<AcaoBotEntity>().CountAsync(a => a.AplicacaoId == appId, Ct)).Should().Be(0);
        }
    }
}
