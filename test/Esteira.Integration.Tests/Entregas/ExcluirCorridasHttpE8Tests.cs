using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Sessao;
using Esteira.Data.Fatias;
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
    // E8.5 (critério 10): corridas do Excluir Fatia Pronta com PostgreSQL real, por HTTP e com barreira. Cada par lê o estado, espera o outro
    // (barreira "mole": se o perdedor ficar preso no bloqueio da Aplicação, a barreira solta sozinha) e só então grava. Resultado esperado:
    // uma vence e a outra recusa com 409, nunca 500, nunca Entrega com Fatia excluída, nunca duas issues.
    [Trait("Fatia", "E8")]
    public sealed class ExcluirCorridasHttpE8Tests : IClassFixture<ApiDeTeste>
    {
        private const string Mapa = """
            ## Mapa de fatias

            | Status | Fatia | Título | Repositório | Risco | Depende de |
            |---|---|---|---|---|---|
            | feito | B2 | Primeira | api | baixo | — |
            | feito | B3 | Segunda | api | baixo | — |
            """;

        private const string Motivo = "Fatia substituída por outra abordagem";

        // Segura quem chega até os dois chegarem; passados 5 s solta (o perdedor pode estar parado num bloqueio e nunca chegar).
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

        // Estado comum à fábrica: o que cada teste arma antes de disparar.
        private sealed class Controle
        {
            public volatile Barreira? DepoisDeLerPronta;
            public volatile Barreira? DepoisDeListarEntregas;
            public volatile Barreira? AntesDoPedidoDeLimpeza;
            public readonly AsyncLocal<bool> EmPedido = new();
            public Func<Task>? AoLerPronta;
            public int Criacoes;
            public readonly ConcurrentDictionary<string, long> Issues = new();
            public long ProximaIssue = 100;
        }

        private sealed class ProntaComBarreira(IFatiaProntaParaExcluir interna, Controle controle) : IFatiaProntaParaExcluir
        {
            public async Task<Result<FatiaProntaLida>> LerAsync(Guid aplicacaoPublicId, string codigo, CancellationToken cancellationToken = default)
            {
                var lida = await interna.LerAsync(aplicacaoPublicId, codigo, cancellationToken);
                if (controle.AoLerPronta is { } gancho) await gancho();
                if (controle.DepoisDeLerPronta is { } b) await b.EsperarAsync();
                return lida;
            }
        }

        private sealed class EntregasComBarreira(IEntregasDasFatiasQuery interna, Controle controle) : IEntregasDasFatiasQuery
        {
            public async Task<IReadOnlyDictionary<string, Guid>> ListarAsync(Guid aplicacaoPublicId, CancellationToken cancellationToken = default)
            {
                var lido = await interna.ListarAsync(aplicacaoPublicId, cancellationToken);
                if (controle.DepoisDeListarEntregas is { } b) await b.EsperarAsync();
                return lido;
            }
        }

        // Os dois pedidos chegam juntos ao PedidoDeLimpeza (a leitura do Painel, antes, também lista issues e por isso não serve de ponto de barreira).
        private sealed class PedidoComBarreira(IPedidoDeLimpeza interno, Controle controle) : IPedidoDeLimpeza
        {
            public async Task<Result<long>> PedirAsync(DestinoDaLimpeza destino, string codigoFatia, string motivo, string excluidaPor, CancellationToken cancellationToken = default)
            {
                if (controle.AntesDoPedidoDeLimpeza is { } b) await b.EsperarAsync();
                controle.EmPedido.Value = true;
                return await interno.PedirAsync(destino, codigoFatia, motivo, excluidaPor, cancellationToken);
            }
        }

        private readonly InfraestruturaFixture _infra;
        private readonly Controle _c = new();
        private readonly WebApplicationFactory<Program> _api;

        public ExcluirCorridasHttpE8Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                foreach (var f in new[] { "A1", "E1a", "E4", "E7", "E7b", "E8" })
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
                        // Enxerga o que existe no instante da listagem e, dentro do pedido de limpeza, demora um pouco antes de devolver: sem serializar
                        // o listar+criar os dois pedidos veem "nenhuma issue" e criam duas; com o lock o segundo só lista depois de o primeiro criar.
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

                    s.RemoveAll<IEntregasDasFatiasQuery>();
                    s.AddScoped<IEntregasDasFatiasQuery>(sp => new EntregasComBarreira(ActivatorUtilities.CreateInstance<EntregasDasFatiasQuery>(sp), _c));
                    var original = s.Single(d => d.ServiceType == typeof(IPedidoDeLimpeza));
                    s.Remove(original);
                    s.AddScoped<IPedidoDeLimpeza>(sp => new PedidoComBarreira(
                        (IPedidoDeLimpeza)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), _c));
                    s.RemoveAll<IFatiaProntaParaExcluir>();
                    s.AddScoped<IFatiaProntaParaExcluir>(sp => new ProntaComBarreira(ActivatorUtilities.CreateInstance<FatiaProntaParaExcluir>(sp), _c));
                });
            });
        }

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed record Cena(Guid App, ProjetoEntity P0, ProjetoEntity P1, string Negocio1, string Negocio2, string Membro, long AplicacaoId, long EntregaZ1Id);

        private async Task<Cena> CenaAsync()
        {
            var c = await CenarioDeEntrega.CriarAsync(_infra, 2, "Z1");
            string n1 = $"sub-n1-{Guid.NewGuid():N}", n2 = $"sub-n2-{Guid.NewGuid():N}", membro = $"sub-m-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var app = await ctx.Set<AplicacaoEntity>().FindAsync([c.Aplicacao.Id], Ct);
            app!.DefinirWorkspace(ContextoDoCadastro.IdUnico(), "g/app-workspace");
            foreach (var projeto in c.Projetos)
                ctx.Add(AmbienteProjetoEntity.Criar(projeto.Id, AmbienteDeploy.Qa).Value);
            foreach (var (sub, papel) in new[] { (n1, PapelAplicacao.AprovadorNegocio), (n2, PapelAplicacao.AprovadorNegocio), (membro, PapelAplicacao.Membro) })
            {
                ctx.Add(PessoaEntity.Criar(sub, "Pessoa", $"{sub}@x.com", DateTime.UtcNow));
                ctx.Add(PapelAplicacaoEntity.Criar(app.Id, sub, papel));
            }
            await ctx.SaveChangesAsync(Ct);
            return new Cena(app.PublicId, c.Projetos[0], c.Projetos[1], n1, n2, membro, app.Id, c.Entrega.Id);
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

        private Task<HttpResponseMessage> ExcluirAsync(Cena c, string codigo, string sessao)
            => PostAsync($"/api/v1/aplicacoes/{c.App}/fatias/{codigo}/excluir", JsonSerializer.Serialize(new { motivo = Motivo }), sessao);

        private Task<HttpResponseMessage> ReenviarAsync(Cena c, string codigo, string sessao)
            => PostAsync($"/api/v1/aplicacoes/{c.App}/fatias/{codigo}/limpeza", "{}", sessao);

        private Task<HttpResponseMessage> AbrirAsync(Cena c, string nome, string sessao, params string[] fatias)
            => PostAsync($"/api/v1/aplicacoes/{c.App}/entregas", JsonSerializer.Serialize(new
            {
                nome,
                fluxos = new[] { c.P0, c.P1 }.Select(p => new { projetoId = p.PublicId, tipoMudanca = "minor", fatias }),
            }), sessao);

        private static async Task<string?> CodigoAsync(HttpResponseMessage r)
        {
            var corpo = await r.Content.ReadAsStringAsync(Ct);
            if (r.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(corpo);
            return doc.RootElement.GetProperty("errors")[0].GetProperty("code").GetString();
        }

        private static void SemErro500(params HttpResponseMessage[] respostas)
        {
            foreach (var r in respostas)
                ((int)r.StatusCode).Should().BeLessThan(500, "nenhuma corrida pode virar 500");
        }

        private async Task<int> LinhasExcluidasAsync(Cena c, string codigo)
        {
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            return await ctx.Set<FatiaExcluidaEntity>().CountAsync(f => f.AplicacaoId == c.AplicacaoId && f.CodigoFatia == codigo, Ct);
        }

        private async Task<int> EntregasComAsync(Cena c, string codigo)
        {
            await using var ctx = ContextoDoCadastro.NovoLeitura(_infra);
            return await (
                from ff in ctx.Set<FluxoFatiaEntity>()
                join f in ctx.Set<FluxoEntity>() on ff.FluxoId equals f.Id
                join e in ctx.Set<EntregaEntity>() on f.EntregaId equals e.Id
                where e.AplicacaoId == c.AplicacaoId && ff.CodigoFatia == codigo
                select e.Id).Distinct().CountAsync(Ct);
        }

        [Fact, DisplayName("10: Excluir e Excluir da mesma Fatia Pronta: um 200, o outro 409; uma linha e uma só issue")]
        public async Task ExcluirContraExcluir()
        {
            var c = await CenaAsync();
            var s1 = await SessaoAsync(c.Negocio1);
            var s2 = await SessaoAsync(c.Negocio2);
            _c.DepoisDeLerPronta = new Barreira(2);

            var r = await Task.WhenAll(ExcluirAsync(c, "B2", s1), ExcluirAsync(c, "B2", s2));
            _c.DepoisDeLerPronta = null;

            SemErro500(r);
            r.Count(x => x.StatusCode == HttpStatusCode.OK).Should().Be(1, string.Join(" | ", r.Select(x => x.StatusCode)));
            var perdedora = r.Single(x => x.StatusCode == HttpStatusCode.Conflict);
            (await CodigoAsync(perdedora)).Should().BeOneOf("exclusao.conflito", "exclusao.fatia-nao-pronta");
            (await LinhasExcluidasAsync(c, "B2")).Should().Be(1);
            _c.Criacoes.Should().Be(1, "só o vencedor pede a limpeza");
        }

        [Fact, DisplayName("10: Excluir e Abrir Entrega com a mesma Fatia: uma vence, a outra recusa; nunca Entrega com Fatia excluída")]
        public async Task ExcluirContraAbrir()
        {
            var c = await CenaAsync();
            var negocio = await SessaoAsync(c.Negocio1);
            var membro = await SessaoAsync(c.Membro);
            _c.DepoisDeLerPronta = new Barreira(2);
            _c.DepoisDeListarEntregas = new Barreira(2);

            var excluir = ExcluirAsync(c, "B3", negocio);
            var abrir = AbrirAsync(c, "Entrega da B3", membro, "B3");
            var r = await Task.WhenAll(excluir, abrir);
            _c.DepoisDeLerPronta = null;
            _c.DepoisDeListarEntregas = null;

            SemErro500(r);
            var (e, a) = (r[0], r[1]);
            (e.StatusCode == HttpStatusCode.OK && a.StatusCode == HttpStatusCode.Created).Should().BeFalse("Fatia excluída não pode ir numa Entrega aberta");
            if (e.StatusCode == HttpStatusCode.OK)
            {
                a.StatusCode.Should().BeOneOf(HttpStatusCode.Conflict, HttpStatusCode.UnprocessableEntity);
                (await CodigoAsync(a)).Should().BeOneOf("entrega.fatia-nao-pronta");
                (await EntregasComAsync(c, "B3")).Should().Be(0);
                (await LinhasExcluidasAsync(c, "B3")).Should().Be(1);
            }
            else
            {
                a.StatusCode.Should().Be(HttpStatusCode.Created, await a.Content.ReadAsStringAsync(Ct));
                e.StatusCode.Should().Be(HttpStatusCode.Conflict);
                (await CodigoAsync(e)).Should().Be("exclusao.fatia-em-entrega");
                (await EntregasComAsync(c, "B3")).Should().Be(1);
                (await LinhasExcluidasAsync(c, "B3")).Should().Be(0);
            }
        }

        [Fact, DisplayName("10: Excluir Pronta contra Excluir aguardando (E7b) da mesma Fatia: um aceito, o outro 409; nunca as duas exclusões")]
        public async Task ExcluirProntaContraAguardando()
        {
            var c = await CenaAsync();
            var s1 = await SessaoAsync(c.Negocio1);
            var s2 = await SessaoAsync(c.Negocio2);

            // O Excluir da Pronta já leu "sem Liberação" e o GitLab; a Fatia passa a aguardar (a Entrega dela conclui) e o outro Excluir
            // (aguardando) é aceito antes de o primeiro gravar.
            var lido = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var solto = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _c.AoLerPronta = async () => { lido.TrySetResult(); await solto.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct); };
            var pronta = ExcluirAsync(c, "B2", s1);
            await lido.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            _c.AoLerPronta = null;

            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var z1 = await ctx.Set<EntregaEntity>().SingleAsync(e => e.Id == c.EntregaZ1Id, Ct);
                ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaEm)).CurrentValue = DateTime.UtcNow;
                ctx.Entry(z1).Property(nameof(EntregaEntity.LiberacaoDecididaPorSub)).CurrentValue = c.Negocio1;
                ctx.Add(LiberacaoDaFatiaEntity.Criar(c.AplicacaoId, c.EntregaZ1Id, "B2", semFlag: false, DateTime.UtcNow));
                await ctx.SaveChangesAsync(Ct);
            }
            var aguardando = await ExcluirAsync(c, "B2", s2);
            solto.TrySetResult();
            var primeira = await pronta;

            SemErro500(primeira, aguardando);
            aguardando.StatusCode.Should().Be(HttpStatusCode.OK, await aguardando.Content.ReadAsStringAsync(Ct));
            primeira.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(primeira)).Should().BeOneOf("exclusao.conflito", "exclusao.fatia-nao-pronta");
            (await LinhasExcluidasAsync(c, "B2")).Should().Be(0, "a Fatia aguardando excluída na LiberacaoDaFatia não ganha também uma FatiaExcluida");
            _c.Criacoes.Should().Be(0);
        }

        [Fact, DisplayName("10: reenvio da limpeza contra reenvio: uma issue só, as duas respostas com o mesmo número")]
        public async Task ReenvioContraReenvio()
        {
            var c = await CenaAsync();
            var s1 = await SessaoAsync(c.Negocio1);
            var s2 = await SessaoAsync(c.Negocio2);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(FatiaExcluidaEntity.Excluir(c.AplicacaoId, "B2", false, c.Negocio1, "Pessoa", Motivo, DateTime.UtcNow).Value);
                await ctx.SaveChangesAsync(Ct);
            }
            _c.AntesDoPedidoDeLimpeza = new Barreira(2);

            var r = await Task.WhenAll(ReenviarAsync(c, "B2", s1), ReenviarAsync(c, "B2", s2));
            _c.AntesDoPedidoDeLimpeza = null;

            SemErro500(r);
            _c.Criacoes.Should().Be(1, "nunca duas issues para a mesma Fatia");
            var numeros = new List<long>();
            foreach (var x in r)
            {
                x.StatusCode.Should().Be(HttpStatusCode.OK, await x.Content.ReadAsStringAsync(Ct));
                using var doc = JsonDocument.Parse(await x.Content.ReadAsStringAsync(Ct));
                numeros.Add(doc.RootElement.GetProperty("issueDeLimpeza").GetProperty("numero").GetInt64());
            }
            numeros.Distinct().Should().ContainSingle();
            await using var leitura = ContextoDoCadastro.NovoLeitura(_infra);
            (await leitura.Set<FatiaExcluidaEntity>().SingleAsync(f => f.AplicacaoId == c.AplicacaoId && f.CodigoFatia == "B2", Ct))
                .IssueDeLimpezaNumero.Should().Be(numeros[0]);
        }
    }
}
