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
    // E3c.4 (spec 16, critérios 10-14, 28): aprovar, reprovar e reabrir por HTTP, com PostgreSQL real e IGitLab falso.
    [Trait("Fatia", "E3c")]
    public sealed class DecidirHotfixHttpE3cTests(ApiDeTeste api, InfraestruturaFixture infra) : IClassFixture<ApiDeTeste>
    {
        private static readonly DateTime T0 = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
        private static readonly string[] Flags = ["P1", "E1a", "E1c", "E3", "E3c"];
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
            public string EstadoDaMr = "opened";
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
                    Result<IReadOnlyList<IssueGitLabDto>>.Sucesso([new IssueGitLabDto(41, "Hotfix: x", "opened", ["ready-for-human"])]));
                gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ =>
                    Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([new MergeRequestGitLabDto(9, "Corrige", _c.EstadoDaMr, "hotfix/x", "#41", null)]));
                gitlab.ObterMergeRequestAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(_ =>
                    Result<MergeRequestDaAcaoGitLabDto>.Sucesso(new(9, _c.EstadoDaMr, "hotfix/x", "abc", "success")));
                s.RemoveAll<IGitLab>();
                s.AddSingleton(gitlab);

                s.RemoveAll<IPessoaRepositorio>();
                s.AddScoped<IPessoaRepositorio>(sp => new PessoasComBarreira(ActivatorUtilities.CreateInstance<PessoaRepositorio>(sp), _c));
            });
        });

        private sealed record Cena(Guid App, long AplicacaoId, long PedidoId, long ProjetoId, long PessoaId, string Sub, long QuemPediuId, string QuemPediu);

        private async Task<Cena> CenaAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(infra);
            var sub = $"sub-dh-{Guid.NewGuid():N}";
            var quemPediu = $"sub-dh-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            var eu = PessoaEntity.Criar(sub, "Aprovador", $"{sub}@x.com", DateTime.UtcNow);
            var autor = PessoaEntity.Criar(quemPediu, "Autor", $"{quemPediu}@x.com", DateTime.UtcNow);
            ctx.AddRange(eu, autor, PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.AprovadorTecnico),
                PapelAplicacaoEntity.Criar(app.Id, quemPediu, PapelAplicacao.AprovadorTecnico));
            await ctx.SaveChangesAsync(Ct);

            var pedido = PedidoDeHotfixEntity.Criar(c.Aplicacao, c.Projetos[0], 41, "Login", ExecutorDoHotfix.Humano, autor, T0).Value;
            await new PedidoDeHotfixRepositorio(ctx).AdicionarAsync(pedido, Ct);
            await ctx.SaveChangesAsync(Ct);
            return new Cena(app.PublicId, app.Id, pedido.Id, c.Projetos[0].Id, eu.Id, sub, autor.Id, quemPediu);
        }

        private static async Task<HttpResponseMessage> EnviarAsync(
            WebApplicationFactory<Program> host, HttpMethod metodo, string url, string sub, object? corpo = null)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", sub, []);
            var id = Guid.NewGuid().ToString("N");
            await host.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            var cliente = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(metodo, url);
            pedido.Headers.Add("Cookie", $"esteira_session={id}");
            pedido.Headers.Add("Origin", "http://localhost");
            if (corpo is not null)
                pedido.Content = new StringContent(JsonSerializer.Serialize(corpo), Encoding.UTF8, "application/json");
            return await cliente.SendAsync(pedido, Ct);
        }

        private static Task<HttpResponseMessage> DecidirAsync(
            WebApplicationFactory<Program> host, Cena c, string acao, object? corpo = null, string? sub = null)
            => EnviarAsync(host, HttpMethod.Post, $"/api/v1/aplicacoes/{c.App}/hotfixes/41/{acao}", sub ?? c.Sub, corpo);

        private async Task<List<AcaoBotEntity>> AcoesAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            return await ctx.Set<AcaoBotEntity>().Where(a => a.AplicacaoId == c.AplicacaoId).ToListAsync(Ct);
        }

        [Theory, DisplayName("10/11: aprovar, reprovar e reabrir respondem 202 e gravam a Ação do bot do pedido")]
        [InlineData("aprovar", "opened")]
        [InlineData("reprovar", "opened")]
        [InlineData("reabrir", "closed")]
        public async Task Decide(string acao, string estadoDaMr)
        {
            var c = await CenaAsync();
            _c.EstadoDaMr = estadoDaMr;
            using var host = Com();

            var r = await DecidirAsync(host, c, acao, acao == "reprovar" ? new { comentario = "faltou teste" } : null);

            var texto = await r.Content.ReadAsStringAsync(Ct);
            r.StatusCode.Should().Be(HttpStatusCode.Accepted, texto);
            using var doc = JsonDocument.Parse(texto);
            var pedida = doc.RootElement.GetProperty("acoes").EnumerateArray().Should().ContainSingle().Subject;
            (pedida.GetProperty("tipo").GetString(), pedida.GetProperty("estado").GetString(), pedida.GetProperty("repositorio").GetString(),
                pedida.GetProperty("mrIid").GetInt64()).Should().Be((acao, "pedida", "api", 9L));
            var gravada = (await AcoesAsync(c)).Should().ContainSingle().Subject;
            (gravada.PedidoDeHotfixId, gravada.FatiaCodigo, gravada.PublicId)
                .Should().Be((c.PedidoId, null, pedida.GetProperty("id").GetGuid()));
        }

        [Fact, DisplayName("13: quem pediu recebe 403 no aprovar, sem Ação")]
        public async Task QuemPediu()
        {
            var c = await CenaAsync();
            using var host = Com();

            var r = await DecidirAsync(host, c, "aprovar", new { motivo = "incidente em produção" }, c.QuemPediu);

            r.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("hotfix.quem-pediu-nao-aprova");
            (await AcoesAsync(c)).Should().BeEmpty();
        }

        [Theory, DisplayName("14: decisão pedida ou executando no banco aparece no GET e bloqueia as permissões")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ListaComDecisao(bool executando)
        {
            var c = await CenaAsync();
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var falhada = AcaoBotEntity.CriarDeHotfix(c.AplicacaoId, c.PedidoId, c.ProjetoId, 9, TipoAcaoBot.Reprovar, 1, c.PessoaId, "faltou teste", T0).Value;
                falhada.Iniciar(T0);
                falhada.Falhar("x", T0);
                var emCurso = AcaoBotEntity.CriarDeHotfix(c.AplicacaoId, c.PedidoId, c.ProjetoId, 9, TipoAcaoBot.Aprovar, 1, c.PessoaId, null, T0).Value;
                if (executando)
                    emCurso.Iniciar(T0);
                ctx.AddRange(falhada, emCurso);
                await ctx.SaveChangesAsync(Ct);
            }

            using var host = Com();

            var r = await EnviarAsync(host, HttpMethod.Get, $"/api/v1/hotfixes?aplicacaoId={c.App}", c.Sub);

            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            var item = doc.RootElement.GetProperty("itens").EnumerateArray().Single();
            item.GetProperty("decisaoEmAndamento").GetString().Should().Be("aprovar");
            item.GetProperty("mr").GetProperty("statusPipeline").GetString().Should().Be("success");
            var permissoes = item.GetProperty("permissoes");
            (permissoes.GetProperty("podeAprovar").GetBoolean(), permissoes.GetProperty("podeReprovar").GetBoolean())
                .Should().Be((false, false));
        }

        [Theory, DisplayName("14: duas decisões simultâneas da mesma MR: uma Ação só; a outra é repetição ou 409")]
        [InlineData("aprovar")]
        [InlineData("reprovar")]
        public async Task Corrida(string segunda)
        {
            using var host = Com();
            for (var rodada = 0; rodada < 5; rodada++)
            {
                var c = await CenaAsync();
                var barreira = new Barreira(2);
                _c.DepoisDeLerPessoa = barreira;

                var respostas = await Task.WhenAll(
                    DecidirAsync(host, c, "aprovar"),
                    DecidirAsync(host, c, segunda, segunda == "reprovar" ? new { comentario = "faltou teste" } : null));
                _c.DepoisDeLerPessoa = null;

                barreira.Chegaram.Should().Be(2);
                var textos = await Task.WhenAll(respostas.Select(r => r.Content.ReadAsStringAsync(Ct)));
                (await AcoesAsync(c)).Should().ContainSingle($"rodada {rodada}: {string.Join(' ', textos)}");
                if (segunda == "aprovar")
                {
                    respostas.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.Accepted, string.Join(' ', textos));
                    textos.Select(t => JsonDocument.Parse(t).RootElement.GetProperty("acoes")[0].GetProperty("id").GetGuid()).Distinct()
                        .Should().ContainSingle();
                }
                else
                {
                    respostas.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.Accepted, HttpStatusCode.Conflict], string.Join(' ', textos));
                    string.Join(' ', textos).Should().Contain("hotfix.decisao-em-andamento");
                }
            }
        }

        [Theory, DisplayName("28: com E3c ou qualquer dependência desligada a rota não existe (404 sem corpo)")]
        [InlineData("E3c")]
        [InlineData("P1")]
        [InlineData("E3")]
        public async Task FlagDesligada(string flag)
        {
            var c = await CenaAsync();
            using var host = Com(flag);

            var r = await DecidirAsync(host, c, "aprovar");

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().BeEmpty();
        }
    }
}
