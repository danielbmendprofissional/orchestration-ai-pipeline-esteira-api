using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Aplicacoes;
using Esteira.Data.Entregas;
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
    // E3c.5 (spec 16, critérios 15, 18, 28): abrir a Entrega do hotfix por HTTP, com PostgreSQL real, barreira e IGitLab falso.
    [Trait("Fatia", "E3c")]
    public sealed class AbrirEntregaDeHotfixHttpE3cTests(ApiDeTeste api, InfraestruturaFixture infra) : IClassFixture<ApiDeTeste>
    {
        private static readonly DateTime T0 = new(2026, 12, 22, 9, 0, 0, DateTimeKind.Utc);
        private static readonly string[] Flags = ["P1", "E1a", "E1c", "E3", "E3c"];
        private const string ShaVerde = "1111111111111111111111111111111111111111";
        private const string ShaDoMerge = "2222222222222222222222222222222222222222";
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        // Segura quem chega até os dois chegarem; passados 5 s solta.
        private sealed class Barreira(int participantes)
        {
            private readonly TaskCompletionSource _todos = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _chegaram;
            public int Chegaram => _chegaram;

            public async Task EsperarAsync()
            {
                if (Interlocked.Increment(ref _chegaram) >= participantes)
                    _todos.TrySetResult();
                await Task.WhenAny(_todos.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            }
        }

        private sealed class Controle
        {
            public volatile Barreira? DepoisDeLerPessoa;
            public volatile bool Contem = true;
        }

        private sealed class PessoasComBarreira(IPessoaRepositorio interno, Controle controle) : IPessoaRepositorio
        {
            public async Task<PessoaEntity?> ObterPorSubAsync(string sub, CancellationToken cancellationToken = default)
            {
                var pessoa = await interno.ObterPorSubAsync(sub, cancellationToken);
                if (controle.DepoisDeLerPessoa is { } b) await b.EsperarAsync();
                return pessoa;
            }

            public Task<PessoaEntity?> ObterPorIdAsync(long id, CancellationToken cancellationToken = default) => interno.ObterPorIdAsync(id, cancellationToken);

            public Task AdicionarAsync(PessoaEntity pessoa, CancellationToken cancellationToken = default) => interno.AdicionarAsync(pessoa, cancellationToken);
        }

        private readonly Controle _c = new();

        private WebApplicationFactory<Program> Com(string? desligada = null) => api.WithWebHostBuilder(b =>
        {
            foreach (var f in Flags.Append("A1"))
                b.UseSetting($"Features:{f}", f == desligada ? string.Empty : "true");
            b.UseSetting("GitLab:Url", "https://gitlab.exemplo.com");
            b.ConfigureTestServices(s =>
            {
                var gitlab = Substitute.For<IGitLab>();
                gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(
                    Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([new IssueGitLabDto(41, "Hotfix: Login", "closed", ["ready-for-human"])]));
                gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(
                    Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([new MergeRequestGitLabDto(9, "Corrige", "merged", "hotfix/x", "#41", null)]));
                gitlab.ObterMergeRequestAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(
                    Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(9, "merged", "hotfix/x", "abc", "success", ShaDoMerge)));
                gitlab.ObterUltimoShaVerdeAsync(Arg.Any<string>(), Arg.Any<long>(), "main", Arg.Any<CancellationToken>()).Returns(Result<string>.Sucesso(ShaVerde));
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);

                var historico = Substitute.For<IHistoricoDoGitLab>();
                historico.ContemCommitAsync(Arg.Any<string>(), Arg.Any<long>(), ShaDoMerge, ShaVerde, Arg.Any<CancellationToken>())
                    .Returns(_ => Result<bool>.Sucesso(_c.Contem));
                s.RemoveAll<IHistoricoDoGitLab>();
                s.AddSingleton(historico);

                s.RemoveAll<IPessoaRepositorio>();
                s.AddScoped<IPessoaRepositorio>(sp => new PessoasComBarreira(ActivatorUtilities.CreateInstance<PessoaRepositorio>(sp), _c));
            });
        });

        private sealed record Cena(Guid App, long AplicacaoId, long PedidoId, long ProjetoId, string Sub);

        private async Task<Cena> CenaAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var sub = $"sub-ae-{Guid.NewGuid():N}";
            var quemPediu = $"sub-ae-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            var eu = PessoaEntity.Criar(sub, "Membro", $"{sub}@x.com", DateTime.UtcNow);
            var autor = PessoaEntity.Criar(quemPediu, "Autor", $"{quemPediu}@x.com", DateTime.UtcNow);
            ctx.AddRange(eu, autor, PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.Membro),
                AmbienteProjetoEntity.Criar(c.Projetos[0].Id, AmbienteDeploy.Qa, true).Value);
            await ctx.SaveChangesAsync(Ct);

            var pedido = PedidoDeHotfixEntity.Criar(c.Aplicacao, c.Projetos[0], 41, "Login", ExecutorDoHotfix.Humano, autor, T0).Value;
            await new PedidoDeHotfixRepositorio(ctx).AdicionarAsync(pedido, Ct);
            await ctx.SaveChangesAsync(Ct);
            return new Cena(app.PublicId, app.Id, pedido.Id, c.Projetos[0].Id, sub);
        }

        private static async Task<HttpResponseMessage> AbrirAsync(WebApplicationFactory<Program> host, Cena c)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", c.Sub, []);
            var id = Guid.NewGuid().ToString("N");
            await host.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, c.Sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            var cliente = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/aplicacoes/{c.App}/hotfixes/41/entrega");
            pedido.Headers.Add("Cookie", $"esteira_session={id}");
            pedido.Headers.Add("Origin", "http://localhost");
            pedido.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            return await cliente.SendAsync(pedido, Ct);
        }

        private async Task<List<EntregaEntity>> EntregasDoPedidoAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<EntregaEntity>().Include(e => e.Fluxos).ThenInclude(f => f.Fatias).Where(e => e.PedidoDeHotfixId == c.PedidoId).ToListAsync(Ct);
        }

        [Fact, DisplayName("15: abrir responde 201 com o id, cria a Entrega hotfix (Fluxo Patch, sem Fatias, no SHA verde) e grava o disparo do QA")]
        public async Task Abre()
        {
            var c = await CenaAsync();
            using var host = Com();

            var r = await AbrirAsync(host, c);

            var texto = await r.Content.ReadAsStringAsync(Ct);
            r.StatusCode.Should().Be(HttpStatusCode.Created, texto);
            var entrega = (await EntregasDoPedidoAsync(c)).Should().ContainSingle().Subject;
            JsonDocument.Parse(texto).RootElement.GetProperty("id").GetGuid().Should().Be(entrega.PublicId);
            r.Headers.Location!.ToString().Should().EndWith($"/api/v1/entregas/{entrega.PublicId}");
            (entrega.Tipo, entrega.Nome).Should().Be((TipoEntrega.Hotfix, "Login"));
            var fluxo = entrega.Fluxos.Should().ContainSingle().Subject;
            (fluxo.TipoMudanca, fluxo.Sha).Should().Be((TipoMudanca.Patch, ShaVerde));
            await using var ctx = ContextoDoCadastro.Novo(infra);
            fluxo.Fatias.Should().BeEmpty();
            var acao = await ctx.Set<AcaoBotEntity>().Where(a => a.AplicacaoId == c.AplicacaoId && a.FluxoId == fluxo.Id).ToListAsync(Ct);
            acao.Should().ContainSingle().Which.Tipo.Should().Be(TipoAcaoBot.DispararFluxo);
        }

        [Fact, DisplayName("17: sem o merge no último SHA verde a rota responde 409 hotfix.correcao-sem-pipeline-verde e nada é gravado")]
        public async Task SemOMerge()
        {
            var c = await CenaAsync();
            _c.Contem = false;
            using var host = Com();

            var r = await AbrirAsync(host, c);

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("hotfix.correcao-sem-pipeline-verde");
            (await EntregasDoPedidoAsync(c)).Should().BeEmpty();
        }

        [Fact, DisplayName("18: duas aberturas simultâneas do mesmo pedido criam uma Entrega e recusam a outra com 409 hotfix.entrega-ja-aberta")]
        public async Task Corrida()
        {
            using var host = Com();
            for (var rodada = 0; rodada < 5; rodada++)
            {
                var c = await CenaAsync();
                var barreira = new Barreira(2);
                _c.DepoisDeLerPessoa = barreira;

                var respostas = await Task.WhenAll(AbrirAsync(host, c), AbrirAsync(host, c));
                _c.DepoisDeLerPessoa = null;

                barreira.Chegaram.Should().Be(2);
                var textos = await Task.WhenAll(respostas.Select(r => r.Content.ReadAsStringAsync(Ct)));
                respostas.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Created, HttpStatusCode.Conflict], $"rodada {rodada}: {string.Join(' ', textos)}");
                string.Join(' ', textos).Should().Contain("hotfix.entrega-ja-aberta");
                (await EntregasDoPedidoAsync(c)).Should().ContainSingle();
            }
        }

        [Theory, DisplayName("28: com E3c ou qualquer dependência desligada a rota não existe (404 sem corpo)")]
        [InlineData("E3c")]
        [InlineData("E1c")]
        public async Task FlagDesligada(string flag)
        {
            var c = await CenaAsync();
            using var host = Com(flag);

            var r = await AbrirAsync(host, c);

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
        }
    }
}
