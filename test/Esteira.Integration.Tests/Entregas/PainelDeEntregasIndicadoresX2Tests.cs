using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Esteira.Data.Entregas;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Esteira.Integration.Tests.Entregas
{
    // X2.2, critérios 6 a 9: publicações, gate e tempos do painel, com PostgreSQL real. As datas das Etapas e das decisões são
    // gravadas direto (o domínio só aceita o "agora"), sempre relativas à segunda-feira da semana atual (UTC).
    [Trait("Fatia", "X2")]
    public sealed class PainelDeEntregasIndicadoresX2Tests : IClassFixture<ApiDeTeste>, IAsyncDisposable
    {
        private const string Rota = "/api/v1/entregas/painel";

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _api;

        public PainelDeEntregasIndicadoresX2Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _api = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("Features:X2", "true");
                b.UseSetting("Features:E1c", "true");
                b.UseSetting("Features:E1b", "true");
            });
        }

        // Segunda-feira 00:00 UTC da semana atual; as datas dos testes saem dela (o relógio da API é o do sistema).
        private static readonly DateTime Seg = DateTime.UtcNow.Date.AddDays(-(((int)DateTime.UtcNow.DayOfWeek + 6) % 7));

        private static DateTime Semana(int deslocamento) => DateTime.SpecifyKind(Seg.AddDays(7 * deslocamento), DateTimeKind.Utc);

        // Uma Aplicação onde `Sub` tem papel, com um Projeto; cada Entrega nova tem um Fluxo nesse Projeto.
        private sealed class Cenario(InfraestruturaFixture infra)
        {
            public string Sub { get; } = $"sub-x2-{Guid.NewGuid():N}";
            public AplicacaoEntity Aplicacao { get; private set; } = default!;
            public PessoaEntity Pessoa { get; private set; } = default!;
            public ProjetoEntity Projeto { get; private set; } = default!;

            public static async Task<Cenario> CriarAsync(InfraestruturaFixture infra, bool comPapel = true)
            {
                var c = new Cenario(infra);
                await using var ctx = ContextoDoCadastro.Novo(infra);
                c.Aplicacao = AplicacaoEntity.Criar("X2-Indicadores|App", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
                c.Pessoa = PessoaEntity.Criar(Guid.NewGuid().ToString(), "Fulano", "f@x.com", CenarioDeEntrega.T0);
                ctx.AddRange(c.Aplicacao, c.Pessoa);
                await ctx.SaveChangesAsync(Ct);

                c.Projeto = ProjetoEntity.Criar(c.Aplicacao.Id, ContextoDoCadastro.IdUnico(), "g/api", "api", Stack.Dotnet);
                ctx.Add(c.Projeto);
                if (comPapel)
                    ctx.Add(PapelAplicacaoEntity.Criar(c.Aplicacao.Id, c.Sub, PapelAplicacao.Membro));
                await ctx.SaveChangesAsync(Ct);
                return c;
            }

            // Abre uma Entrega com um Fluxo e devolve o id do Fluxo.
            public async Task<long> NovoFluxoAsync(DateTime abertaEm)
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                var fluxo = new FluxoDaEntrega(Projeto, true, TipoMudanca.Minor, [new FatiaDaEntrega("B2", true)]);
                var entrega = EntregaEntity.Abrir(Aplicacao, Pessoa, [fluxo], abertaEm, "Entrega X2").Value;
                await new EntregaRepositorio(ctx).AdicionarAsync(entrega, Ct);
                await ctx.SaveChangesAsync(Ct);
                return entrega.Fluxos[0].Id;
            }

            public Task ConcluirAsync(long fluxoId, string etapa, DateTime em) => EtapaAsync(fluxoId, etapa, "concluido", em);

            public async Task EtapaAsync(long fluxoId, string etapa, string estado, DateTime em)
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                await ctx.Database.ExecuteSqlRawAsync(
                    "UPDATE esteira.\"EtapaFluxo\" SET \"Estado\" = {2}, \"AtualizadaEm\" = {3} WHERE \"FluxoId\" = {0} AND \"Etapa\" = {1}",
                    [fluxoId, etapa, estado, em], Ct);
            }

            public async Task SuperarAsync(long fluxoId)
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                await ctx.Database.ExecuteSqlRawAsync("UPDATE esteira.\"Fluxo\" SET \"SuperadoEm\" = now() WHERE \"Id\" = {0}", [fluxoId], Ct);
            }

            public async Task CancelarEntregaAsync(long fluxoId)
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                await ctx.Database.ExecuteSqlRawAsync(
                    "UPDATE esteira.\"Entrega\" SET \"Situacao\" = 'cancelada' WHERE \"Id\" = (SELECT \"EntregaId\" FROM esteira.\"Fluxo\" WHERE \"Id\" = {0})",
                    [fluxoId], Ct);
            }

            public async Task LiberarAsync(long fluxoId, DateTime em)
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                await ctx.Database.ExecuteSqlRawAsync(
                    "UPDATE esteira.\"Entrega\" SET \"LiberacaoDecididaEm\" = {1} WHERE \"Id\" = (SELECT \"EntregaId\" FROM esteira.\"Fluxo\" WHERE \"Id\" = {0})",
                    [fluxoId, em], Ct);
            }

            public async Task DecidirGateAsync(
                long fluxoId, AmbienteDeploy ambiente, DecisaoGate decisao, DateTime em, long pipeline, MomentoDoGate momento = MomentoDoGate.Gate)
            {
                await using var ctx = ContextoDoCadastro.Novo(infra);
                ctx.Add(DecisaoDoGateEntity.Criar(
                    fluxoId, ambiente, momento, new AvaliacaoDoGate(decisao, new ContagemDeSeveridade(0, 0, 0, 0), null), pipeline, em));
                await ctx.SaveChangesAsync(Ct);
            }
        }

        private async Task<JsonObject> PainelAsync(Cenario c)
        {
            var sessao = await ExcecoesHttp.SessaoAsync(_api, c.Sub, []);
            var r = await ExcecoesHttp.EnviarAsync(_api, HttpMethod.Get, Rota, sessao);
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            return (await ExcecoesHttp.JsonAsync(r)).AsObject();
        }

        private static string Chave(DateTime segunda) => segunda.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static int Publicacoes(JsonObject painel, int semana)
            => painel["publicacoesPorSemana"]!.AsArray().Single(s => s!["semana"]!.GetValue<string>() == Chave(Semana(semana)))!["total"]!.GetValue<int>();

        private static (int Liberado, int Bloqueado) Gate(JsonObject painel, int semana)
        {
            var s = painel["gatePorSemana"]!.AsArray().Single(s => s!["semana"]!.GetValue<string>() == Chave(Semana(semana)))!;
            return (s["liberado"]!.GetValue<int>(), s["bloqueado"]!.GetValue<int>());
        }

        private static JsonNode TempoDe(JsonObject painel, string etapa)
            => painel["tempoPorEtapa"]!.AsArray().Single(t => t!["etapa"]!.GetValue<string>() == etapa)!;

        // --- Critério 6: publicações por semana ---

        [Fact, DisplayName("Critério 6: Fluxo com prd concluída na semana conta uma vez nela; superado, Entrega cancelada, fora da janela e outra Aplicação não contam")]
        public async Task PublicacoesPorSemana()
        {
            var c = await Cenario.CriarAsync(_infra);
            var outra = await Cenario.CriarAsync(_infra, comPapel: false);
            foreach (var (deslocamento, horas) in new[] { (-2, 3), (-2, 10), (0, 1) })
            {
                var f = await c.NovoFluxoAsync(Semana(deslocamento).AddHours(-30));
                await c.ConcluirAsync(f, "prd", Semana(deslocamento).AddHours(horas));
            }

            var superado = await c.NovoFluxoAsync(Semana(-2).AddHours(-30));
            await c.ConcluirAsync(superado, "prd", Semana(-2).AddHours(4));
            await c.SuperarAsync(superado);

            var cancelada = await c.NovoFluxoAsync(Semana(-2).AddHours(-30));
            await c.ConcluirAsync(cancelada, "prd", Semana(-2).AddHours(5));
            await c.CancelarEntregaAsync(cancelada);

            var antiga = await c.NovoFluxoAsync(Semana(-8).AddHours(-30));
            await c.ConcluirAsync(antiga, "prd", Semana(-8).AddHours(5));

            var alheio = await outra.NovoFluxoAsync(Semana(-2).AddHours(-30));
            await outra.ConcluirAsync(alheio, "prd", Semana(-2).AddHours(6));

            var naoConcluido = await c.NovoFluxoAsync(Semana(-2).AddHours(-30));
            await c.EtapaAsync(naoConcluido, "prd", "falhou", Semana(-2).AddHours(7));

            var painel = await PainelAsync(c);

            Publicacoes(painel, -2).Should().Be(2);
            Publicacoes(painel, 0).Should().Be(1);
            painel["publicacoesPorSemana"]!.AsArray().Sum(s => s!["total"]!.GetValue<int>()).Should().Be(3);
        }

        [Fact, DisplayName("Critério 6: segunda 00:00 UTC pertence à semana que começa nela; um tick antes, à anterior")]
        public async Task SemanaDeFronteira()
        {
            var c = await Cenario.CriarAsync(_infra);
            var naSegunda = await c.NovoFluxoAsync(Semana(-3).AddDays(-2));
            await c.ConcluirAsync(naSegunda, "prd", Semana(-1));
            var umTickAntes = await c.NovoFluxoAsync(Semana(-3).AddDays(-2));
            await c.ConcluirAsync(umTickAntes, "prd", Semana(-1).AddTicks(-1));
            var primeiraDaJanela = await c.NovoFluxoAsync(Semana(-9));
            await c.ConcluirAsync(primeiraDaJanela, "prd", Semana(-7));
            var antesDaJanela = await c.NovoFluxoAsync(Semana(-9));
            await c.ConcluirAsync(antesDaJanela, "prd", Semana(-7).AddTicks(-1));

            var painel = await PainelAsync(c);

            Publicacoes(painel, -1).Should().Be(1);
            Publicacoes(painel, -2).Should().Be(1);
            Publicacoes(painel, -7).Should().Be(1);
            painel["publicacoesPorSemana"]!.AsArray().Sum(s => s!["total"]!.GetValue<int>()).Should().Be(3);
        }

        // --- Critério 7: gate ---

        [Fact, DisplayName("Critério 7: a decisão do gate conta como liberado ou bloqueado na semana; sobrescrita conta só a vigente")]
        public async Task GatePorSemana()
        {
            var c = await Cenario.CriarAsync(_infra);
            var outra = await Cenario.CriarAsync(_infra, comPapel: false);
            var f1 = await c.NovoFluxoAsync(Semana(-3));
            // Reexecutada: bloqueou numa semana, liberou na seguinte (pipeline novo): só a última vale.
            await c.DecidirGateAsync(f1, AmbienteDeploy.Qa, DecisaoGate.Bloqueado, Semana(-2).AddHours(1), 1);
            await c.DecidirGateAsync(f1, AmbienteDeploy.Qa, DecisaoGate.Liberado, Semana(-1).AddHours(1), 2);
            // Outro Ambiente e outro Momento do mesmo Fluxo: decisões vigentes próprias.
            await c.DecidirGateAsync(f1, AmbienteDeploy.Hml, DecisaoGate.Bloqueado, Semana(-1).AddHours(2), 3);
            await c.DecidirGateAsync(f1, AmbienteDeploy.Hml, DecisaoGate.Liberado, Semana(-1).AddHours(3), 4, MomentoDoGate.Resultado);
            var f2 = await c.NovoFluxoAsync(Semana(-3));
            await c.DecidirGateAsync(f2, AmbienteDeploy.Qa, DecisaoGate.Liberado, Semana(0).AddHours(1), 5);
            var superado = await c.NovoFluxoAsync(Semana(-3));
            await c.DecidirGateAsync(superado, AmbienteDeploy.Qa, DecisaoGate.Liberado, Semana(-1).AddHours(4), 6);
            await c.SuperarAsync(superado);
            var cancelada = await c.NovoFluxoAsync(Semana(-3));
            await c.DecidirGateAsync(cancelada, AmbienteDeploy.Qa, DecisaoGate.Bloqueado, Semana(-1).AddHours(5), 7);
            await c.CancelarEntregaAsync(cancelada);
            var alheio = await outra.NovoFluxoAsync(Semana(-3));
            await outra.DecidirGateAsync(alheio, AmbienteDeploy.Qa, DecisaoGate.Liberado, Semana(-1).AddHours(6), 8);

            var painel = await PainelAsync(c);

            Gate(painel, -2).Should().Be((0, 0));
            Gate(painel, -1).Should().Be((2, 1));
            Gate(painel, 0).Should().Be((1, 0));
        }

        // --- Critério 8: tempo até produção ---

        [Fact, DisplayName("Critério 8: o tempo médio até produção é a média de abertura a prd dos publicados na janela, com a amostra")]
        public async Task TempoMedioAteProducao()
        {
            var c = await Cenario.CriarAsync(_infra);
            var a = await c.NovoFluxoAsync(Semana(-2));
            await c.ConcluirAsync(a, "prd", Semana(-2).AddHours(10));
            var b = await c.NovoFluxoAsync(Semana(-1));
            await c.ConcluirAsync(b, "prd", Semana(-1).AddHours(30));
            var superado = await c.NovoFluxoAsync(Semana(-1));
            await c.ConcluirAsync(superado, "prd", Semana(-1).AddHours(100));
            await c.SuperarAsync(superado);
            var antigo = await c.NovoFluxoAsync(Semana(-12));
            await c.ConcluirAsync(antigo, "prd", Semana(-12).AddHours(500));

            var painel = await PainelAsync(c);

            var tempo = painel["indicadores"]!["tempoMedioAteProducao"]!;
            tempo["horas"]!.GetValue<double>().Should().BeApproximately(20, 0.001);
            tempo["amostra"]!.GetValue<int>().Should().Be(2);
        }

        [Fact, DisplayName("Critério 8: sem Fluxo publicado nas 8 semanas, horas nulo e amostra 0")]
        public async Task SemPublicadoSemTempo()
        {
            var c = await Cenario.CriarAsync(_infra);
            var antigo = await c.NovoFluxoAsync(Semana(-12));
            await c.ConcluirAsync(antigo, "prd", Semana(-12).AddHours(500));
            await c.NovoFluxoAsync(Semana(-1));

            var painel = await PainelAsync(c);

            painel["indicadores"]!["tempoMedioAteProducao"]!["horas"].Should().BeNull();
            painel["indicadores"]!["tempoMedioAteProducao"]!["amostra"]!.GetValue<int>().Should().Be(0);
        }

        // --- Critério 9: tempo por Etapa ---

        [Fact, DisplayName("Critério 9: cada Etapa conta da conclusão da anterior à própria; Liberação, de prd à decisão")]
        public async Task TempoPorEtapa()
        {
            var c = await Cenario.CriarAsync(_infra);
            var t = Semana(-1);
            var f = await c.NovoFluxoAsync(t);
            await c.ConcluirAsync(f, "qa", t.AddHours(2));
            await c.ConcluirAsync(f, "hml", t.AddHours(6));
            await c.ConcluirAsync(f, "prd", t.AddHours(8));
            await c.LiberarAsync(f, t.AddHours(20));
            // Segundo Fluxo: dobra os tempos de QA e HML (média) e não chegou à Liberação.
            var g = await c.NovoFluxoAsync(t);
            await c.ConcluirAsync(g, "qa", t.AddHours(4));
            await c.ConcluirAsync(g, "hml", t.AddHours(16));

            var painel = await PainelAsync(c);

            TempoDe(painel, "abertura")["horas"]!.GetValue<double>().Should().BeApproximately(0, 0.001);
            TempoDe(painel, "abertura")["amostra"]!.GetValue<int>().Should().Be(2);
            TempoDe(painel, "qa")["horas"]!.GetValue<double>().Should().BeApproximately(3, 0.001);
            TempoDe(painel, "qa")["amostra"]!.GetValue<int>().Should().Be(2);
            TempoDe(painel, "hml")["horas"]!.GetValue<double>().Should().BeApproximately(8, 0.001);
            TempoDe(painel, "prd")["horas"]!.GetValue<double>().Should().BeApproximately(2, 0.001);
            TempoDe(painel, "prd")["amostra"]!.GetValue<int>().Should().Be(1);
            TempoDe(painel, "liberacao")["horas"]!.GetValue<double>().Should().BeApproximately(12, 0.001);
            TempoDe(painel, "liberacao")["amostra"]!.GetValue<int>().Should().Be(1);
        }

        [Fact, DisplayName("Critério 9: Etapa pulada fica fora da amostra e a seguinte conta da conclusão anterior; Etapa reexecutada vale pela última conclusão")]
        public async Task EtapaPuladaEReexecutada()
        {
            var c = await Cenario.CriarAsync(_infra);
            var t = Semana(-1);
            var f = await c.NovoFluxoAsync(t);
            await c.EtapaAsync(f, "qa", "pulada", t.AddHours(1));
            await c.ConcluirAsync(f, "hml", t.AddHours(5));
            // prd falhou e foi reexecutada: a conclusão é a última.
            await c.ConcluirAsync(f, "prd", t.AddHours(9));

            var painel = await PainelAsync(c);

            TempoDe(painel, "qa")["horas"].Should().BeNull();
            TempoDe(painel, "qa")["amostra"]!.GetValue<int>().Should().Be(0);
            TempoDe(painel, "hml")["horas"]!.GetValue<double>().Should().BeApproximately(5, 0.001);
            TempoDe(painel, "prd")["horas"]!.GetValue<double>().Should().BeApproximately(4, 0.001);
            TempoDe(painel, "liberacao")["horas"].Should().BeNull();
        }

        [Fact, DisplayName("Critério 9: Fluxo superado, Entrega cancelada, outra Aplicação e conclusão fora da janela ficam fora do tempo por Etapa")]
        public async Task TempoPorEtapaSoDoQueVale()
        {
            var c = await Cenario.CriarAsync(_infra);
            var outra = await Cenario.CriarAsync(_infra, comPapel: false);
            var t = Semana(-1);
            var bom = await c.NovoFluxoAsync(t);
            await c.ConcluirAsync(bom, "qa", t.AddHours(2));
            var superado = await c.NovoFluxoAsync(t);
            await c.ConcluirAsync(superado, "qa", t.AddHours(50));
            await c.SuperarAsync(superado);
            var cancelada = await c.NovoFluxoAsync(t);
            await c.ConcluirAsync(cancelada, "qa", t.AddHours(60));
            await c.CancelarEntregaAsync(cancelada);
            var antigo = await c.NovoFluxoAsync(Semana(-12));
            await c.ConcluirAsync(antigo, "qa", Semana(-12).AddHours(70));
            var alheio = await outra.NovoFluxoAsync(t);
            await outra.ConcluirAsync(alheio, "qa", t.AddHours(80));

            var painel = await PainelAsync(c);

            TempoDe(painel, "qa")["horas"]!.GetValue<double>().Should().BeApproximately(2, 0.001);
            TempoDe(painel, "qa")["amostra"]!.GetValue<int>().Should().Be(1);
        }

        public async ValueTask DisposeAsync() => await ResiduoX2.EncerrarAsync(_infra, "X2-Indicadores");
    }
}
