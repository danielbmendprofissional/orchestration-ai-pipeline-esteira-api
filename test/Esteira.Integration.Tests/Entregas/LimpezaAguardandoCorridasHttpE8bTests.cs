using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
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
    // E8b.2 (critérios 5, 6, 10, 11): a issue de limpeza da Fatia aguardando excluída, por HTTP e com PostgreSQL real. Barreira "mole" como na E8:
    // os dois pedidos chegam juntos ao PedidoDeLimpeza; o resultado esperado é uma issue só, números iguais e nunca 500.
    [Trait("Fatia", "E8b")]
    public sealed class LimpezaAguardandoCorridasHttpE8bTests : IClassFixture<ApiDeTeste>
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | Fatia | Título | Repositório | Risco | Depende de |
            |---|---|---|---|---|---|
            | feito | B2 | Primeira | api | baixo | — |
            """;

        private const string Motivo = "Fatia substituída por outra abordagem";

        private sealed class Barreira(int participantes)
        {
            private readonly TaskCompletionSource _todos = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _chegaram;

            public async Task EsperarAsync()
            {
                if (Interlocked.Increment(ref _chegaram) >= participantes)
                    _todos.TrySetResult();
                await Task.WhenAny(_todos.Task, Task.Delay(TimeSpan.FromSeconds(8)));
            }
        }

        private sealed class Controle
        {
            public volatile Barreira? AntesDoPedido;
            public readonly AsyncLocal<bool> EmPedido = new();
            public int Criacoes;
            public readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> Issues = new();
            public long ProximaIssue = 100;
        }

        private sealed class PedidoComBarreira(IPedidoDeLimpeza interno, Controle controle) : IPedidoDeLimpeza
        {
            public async Task<Result<long>> PedirAsync(DestinoDaLimpeza destino, string codigoFatia, string motivo, string excluidaPor, CancellationToken cancellationToken = default)
            {
                if (controle.AntesDoPedido is { } b) await b.EsperarAsync();
                controle.EmPedido.Value = true;
                return await interno.PedirAsync(destino, codigoFatia, motivo, excluidaPor, cancellationToken);
            }
        }

        private readonly InfraestruturaFixture _infra;
        private readonly Controle _c = new();
        private readonly WebApplicationFactory<Program> _api;

        public LimpezaAguardandoCorridasHttpE8bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                foreach (var f in new[] { "A1", "E1a", "E4", "E7", "E7b", "P1", "E8", "E8b" })
                    b.UseSetting($"Features:{f}", "true");
                b.ConfigureTestServices(s =>
                {
                    var gitlab = Substitute.For<IGitLab>();
                    gitlab.ObterArquivoAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                        .Returns(ci => Task.FromResult(Result<string?>.Sucesso(ci.ArgAt<string>(2) == "specs/README.md" ? Mapa : null)));
                    gitlab.ObterUltimoShaVerdeAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                        .Returns(Task.FromResult(Result<string>.Sucesso("0123456789abcdef0123456789abcdef01234567")));
                    gitlab.ListarMergeRequestsAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
                        .Returns(Task.FromResult(Result<IReadOnlyList<MergeRequestGitLabDto>>.Sucesso([])));
                    gitlab.ListarIssuesAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(async _ =>
                    {
                        IReadOnlyList<IssueGitLabDto> lista = [.. _c.Issues.Select(i => new IssueGitLabDto(i.Value, i.Key, "opened", [PedidoDeLimpeza.Rotulo]))];
                        if (_c.EmPedido.Value) await Task.Delay(300);
                        return Result<IReadOnlyList<IssueGitLabDto>>.Sucesso(lista);
                    });
                    gitlab.CriarIssueAsync(Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
                        .Returns(ci =>
                        {
                            Interlocked.Increment(ref _c.Criacoes);
                            var numero = Interlocked.Increment(ref _c.ProximaIssue);
                            _c.Issues[ci.ArgAt<string>(2)] = numero;
                            return Task.FromResult(Result<long>.Sucesso(numero));
                        });
                    s.RemoveAll<IGitLab>();
                    s.AddSingleton(gitlab);

                    var original = s.Single(d => d.ServiceType == typeof(IPedidoDeLimpeza));
                    s.Remove(original);
                    s.AddScoped<IPedidoDeLimpeza>(sp => new PedidoComBarreira(
                        (IPedidoDeLimpeza)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), _c));
                });
            });
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed record Cena(Guid App, string Negocio1, string Negocio2, long AplicacaoId, long EntregaZ1Id);

        private async Task<Cena> CenaAsync(bool excluida)
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            string n1 = $"sub-n1-{Guid.NewGuid():N}", n2 = $"sub-n2-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            foreach (var projeto in c.Projetos)
                ctx.Add(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Qa).Value);
            foreach (var sub in new[] { n1, n2 })
            {
                ctx.Add(PessoaEntity.Criar(sub, "Pessoa", $"{sub}@x.com", DateTime.UtcNow));
                ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, PapelAplicacao.AprovadorNegocio));
            }

            var z1 = await ctx.Set<EntregaEntity>().SingleAsync(e => e.Id == c.Entrega.Id, Ct);
            ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaEm)).CurrentValue = DateTime.UtcNow;
            ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaPorSub)).CurrentValue = n1;
            var lib = LiberacaoDaFatiaEntity.Criar(app.Id, c.Entrega.Id, "B2", semFlag: false, DateTime.UtcNow);
            if (excluida)
                lib.Excluir(n1, "Pessoa", Motivo, DateTime.UtcNow).IsSuccess.Should().BeTrue();
            ctx.Add(lib);
            await ctx.SaveChangesAsync(Ct);
            return new Cena(app.PublicId, n1, n2, app.Id, c.Entrega.Id);
        }

        private async Task<string> SessaoAsync(string sub)
        {
            var tokens = ProvedorOidcFalso.Tokens("n", sub, []);
            var id = Guid.NewGuid().ToString("N");
            await _api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(id, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)),
                TimeSpan.FromMinutes(5));
            return id;
        }

        private Task<HttpResponseMessage> PostAsync(string url, string json, string sessao)
        {
            var cliente = _api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var pedido = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
            return Task.Run(() => cliente.SendAsync(pedido, Ct), Ct);
        }

        private Task<HttpResponseMessage> ExcluirAsync(Cena c, string sessao)
            => PostAsync($"/api/v1/aplicacoes/{c.App}/fatias/B2/excluir", JsonSerializer.Serialize(new { motivo = Motivo }), sessao);

        private Task<HttpResponseMessage> ReenviarAsync(Cena c, string sessao)
            => PostAsync($"/api/v1/aplicacoes/{c.App}/fatias/B2/limpeza", "{}", sessao);

        private static async Task<long?> NumeroAsync(HttpResponseMessage r)
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            var issue = doc.RootElement.GetProperty("issueDeLimpeza");
            return issue.ValueKind == JsonValueKind.Null ? null : issue.GetProperty("numero").GetInt64();
        }

        private async Task<long?> NumeroGravadoAsync(Cena c)
        {
            await using var leitura = ContextoDoCadastro.NovoLeitura(_infra);
            return (await leitura.Set<LiberacaoDaFatiaEntity>().SingleAsync(l => l.AplicacaoId == c.AplicacaoId && l.CodigoFatia == "B2", Ct)).IssueDeLimpezaNumero;
        }

        [Fact, DisplayName("5: Excluir a Fatia aguardando devolve a issue na resposta e grava o número na Liberação")]
        public async Task ExcluirCriaAIssue()
        {
            var c = await CenaAsync(excluida: false);

            var r = await ExcluirAsync(c, await SessaoAsync(c.Negocio1));

            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync(Ct));
            var numero = await NumeroAsync(r);
            numero.Should().NotBeNull();
            (await NumeroGravadoAsync(c)).Should().Be(numero);
            _c.Criacoes.Should().Be(1);
        }

        [Fact, DisplayName("6: reenvio sobre a Liberação excluída sem número cria a issue; repetir devolve a mesma")]
        public async Task ReenvioCria()
        {
            var c = await CenaAsync(excluida: true);
            var s = await SessaoAsync(c.Negocio1);

            var a = await ReenviarAsync(c, s);
            var b = await ReenviarAsync(c, s);

            a.StatusCode.Should().Be(HttpStatusCode.OK, await a.Content.ReadAsStringAsync(Ct));
            b.StatusCode.Should().Be(HttpStatusCode.OK);
            (await NumeroAsync(b)).Should().Be(await NumeroAsync(a));
            (await NumeroGravadoAsync(c)).Should().Be(await NumeroAsync(a));
            _c.Criacoes.Should().Be(1);
        }

        [Fact, DisplayName("6: Fatia que não está excluída (aguardando): 404 exclusao.nao-encontrada")]
        public async Task SemExclusao()
        {
            var c = await CenaAsync(excluida: false);

            var r = await ReenviarAsync(c, await SessaoAsync(c.Negocio1));

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await r.Content.ReadAsStringAsync(Ct)).Should().Contain("exclusao.nao-encontrada");
        }

        [Fact, DisplayName("10: reenvio contra reenvio na Liberação excluída: uma issue só, as duas respostas com o mesmo número, nunca 500")]
        public async Task ReenvioContraReenvio()
        {
            var c = await CenaAsync(excluida: true);
            var s1 = await SessaoAsync(c.Negocio1);
            var s2 = await SessaoAsync(c.Negocio2);
            _c.AntesDoPedido = new Barreira(2);

            var r = await Task.WhenAll(ReenviarAsync(c, s1), ReenviarAsync(c, s2));
            _c.AntesDoPedido = null;

            foreach (var x in r)
                x.StatusCode.Should().Be(HttpStatusCode.OK, await x.Content.ReadAsStringAsync(Ct));
            _c.Criacoes.Should().Be(1, "nunca duas issues para a mesma Fatia");
            var numeros = new[] { await NumeroAsync(r[0]), await NumeroAsync(r[1]) };
            numeros.Distinct().Should().ContainSingle();
            (await NumeroGravadoAsync(c)).Should().Be(numeros[0]);
        }

        [Fact, DisplayName("10: Excluir aguardando contra reenvio: uma issue só, o número gravado é o devolvido às duas, nunca 500")]
        public async Task ExcluirContraReenvio()
        {
            var c = await CenaAsync(excluida: false);
            var s1 = await SessaoAsync(c.Negocio1);
            var s2 = await SessaoAsync(c.Negocio2);
            _c.AntesDoPedido = new Barreira(2);

            // O Excluir commita e para na barreira; só então o reenvio enxerga a Liberação excluída e chega à mesma barreira.
            var excluir = ExcluirAsync(c, s1);
            for (var i = 0; i < 100; i++)
            {
                await using var leitura = ContextoDoCadastro.NovoLeitura(_infra);
                if (await leitura.Set<LiberacaoDaFatiaEntity>().AnyAsync(l => l.AplicacaoId == c.AplicacaoId && l.Estado == EstadoLiberacao.Excluida, Ct))
                    break;
                await Task.Delay(50, Ct);
            }
            var reenvio = ReenviarAsync(c, s2);
            var r = await Task.WhenAll(excluir, reenvio);
            _c.AntesDoPedido = null;

            foreach (var x in r)
            {
                ((int)x.StatusCode).Should().BeLessThan(500);
                x.StatusCode.Should().Be(HttpStatusCode.OK, await x.Content.ReadAsStringAsync(Ct));
            }
            _c.Criacoes.Should().Be(1, "nunca duas issues para a mesma Fatia");
            var numero = await NumeroGravadoAsync(c);
            numero.Should().NotBeNull();
            (await NumeroAsync(r[1])).Should().Be(numero);
        }
    }

    // E8b.2 (critério 11): com Features:E8b desligada a Liberação excluída não tem reenvio (404 como na E8) e a exclusão não pede issue.
    [Trait("Fatia", "E8b")]
    public sealed class LimpezaAguardandoSemE8bHttpTests : IClassFixture<ApiDeTeste>
    {
        private const string Motivo = "Fatia substituída por outra abordagem";
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;
        private readonly IGitLab _gitlab = Substitute.For<IGitLab>();

        public LimpezaAguardandoSemE8bHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                foreach (var f in new[] { "A1", "E1a", "E4", "E7", "E7b", "P1", "E8" })
                    b.UseSetting($"Features:{f}", "true");
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<IGitLab>();
                    s.AddSingleton(_gitlab);
                });
            });
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        [Fact, DisplayName("11: E8b desligada: Excluir aguardando não pede issue (issueDeLimpeza nulo) e o reenvio é 404 exclusao.nao-encontrada")]
        public async Task SemE8b()
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            var sub = $"sub-n1-{Guid.NewGuid():N}";
            Guid app;
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var a = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
                a!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
                ctx.Add(PessoaEntity.Criar(sub, "Pessoa", $"{sub}@x.com", DateTime.UtcNow));
                ctx.Add(PapelAplicacaoEntity.Criar(a.Id, sub, PapelAplicacao.AprovadorNegocio));
                var z1 = await ctx.Set<EntregaEntity>().SingleAsync(e => e.Id == c.Entrega.Id, Ct);
                ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaEm)).CurrentValue = DateTime.UtcNow;
                ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaPorSub)).CurrentValue = sub;
                ctx.Add(LiberacaoDaFatiaEntity.Criar(a.Id, c.Entrega.Id, "B2", semFlag: false, DateTime.UtcNow));
                await ctx.SaveChangesAsync(Ct);
                app = a.PublicId;
            }

            var tokens = ProvedorOidcFalso.Tokens("n", sub, []);
            var sessao = Guid.NewGuid().ToString("N");
            await _api.Services.GetRequiredService<ISessaoStore>().CriarAsync(
                new SessaoUsuario(sessao, sub, tokens.AccessToken, tokens.RefreshToken, tokens.IdToken, DateTimeOffset.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));
            var cliente = _api.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });

            async Task<HttpResponseMessage> Post(string url, string json)
            {
                var pedido = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
                pedido.Headers.Add("Cookie", $"esteira_session={sessao}");
                return await cliente.SendAsync(pedido, Ct);
            }

            var excluir = await Post($"/api/v1/aplicacoes/{app}/fatias/B2/excluir", JsonSerializer.Serialize(new { motivo = Motivo }));
            var reenvio = await Post($"/api/v1/aplicacoes/{app}/fatias/B2/limpeza", "{}");

            excluir.StatusCode.Should().Be(HttpStatusCode.OK, await excluir.Content.ReadAsStringAsync(Ct));
            using (var doc = JsonDocument.Parse(await excluir.Content.ReadAsStringAsync(Ct)))
                (!doc.RootElement.TryGetProperty("issueDeLimpeza", out var issue) || issue.ValueKind == JsonValueKind.Null).Should().BeTrue();
            reenvio.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await reenvio.Content.ReadAsStringAsync(Ct)).Should().Contain("exclusao.nao-encontrada");
            await _gitlab.DidNotReceiveWithAnyArgs().CriarIssueAsync(default!, default, default!, default!, default!, default);
        }
    }
}
