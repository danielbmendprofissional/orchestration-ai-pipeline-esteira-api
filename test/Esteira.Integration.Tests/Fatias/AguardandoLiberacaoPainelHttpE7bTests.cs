using Esteira.Integration.Tests.Entregas;
using System.ComponentModel;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Entregas;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Fatias
{
    // E7b.5 (critérios 1, 2, 18) na borda HTTP, PostgreSQL real: GET /fatias sobrepõe a LiberacaoDaFatia do banco ao instantâneo do GitLab (falso).
    [Trait("Fatia", "E7b")]
    [Collection("LeitorDeFlags")]
    public sealed class AguardandoLiberacaoPainelHttpE7bTests : IClassFixture<ApiDeTeste>
    {
        private sealed class PainelFalso : IPainelDeFatias
        {
            public Dictionary<string, ResultadoDoPainel> Resultados { get; } = [];

            public Task<ResultadoDoPainel> ObterAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default)
                => Task.FromResult(Resultados[aplicacao.Chave]);

            public Task<IReadOnlyList<ResultadoDoPainel>> ObterAsync(IReadOnlyList<AplicacaoDoPainel> aplicacoes, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<ResultadoDoPainel>>(aplicacoes.Where(a => Resultados.ContainsKey(a.Chave)).Select(a => Resultados[a.Chave]).ToList());

            public Task<ResultadoDoPainel> ObterFrescoAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default)
                => Task.FromResult(Resultados[aplicacao.Chave]);

            public Task<Result> AtualizarAsync(AplicacaoDoPainel aplicacao, CancellationToken cancellationToken = default) => Task.FromResult(Result.Sucesso());
        }

        private readonly InfraestruturaFixture _infra;
        private readonly PainelFalso _painel = new();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public AguardandoLiberacaoPainelHttpE7bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string e7b) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E7", "true");
            b.UseSetting("Features:E7b", e7b);
            b.UseSetting("Features:P1", "true");
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IPainelDeFatias>();
                s.AddSingleton<IPainelDeFatias>(_painel);
                s.RemoveAll<IGitLab>();
                s.AddSingleton(GitLabDaLiberacaoFalso.Novo());
            });
        });

        private static FatiaLida Fatia(string codigo) => new(
            codigo, $"Título {codigo}", "feito", true, [RepositorioFatia.Api], "baixo", true, $"specs/{codigo}.md", 7,
            new ResultadoDeEstado(EstadoDaFatia.ProntaParaEntrega, null, false, false), false);

        private sealed record Cena(ExcecoesHttp.Cenario Base, string Negocio);

        // B2 aguardando; B3 excluída; B4 sem linha na LiberacaoDaFatia (estado lido do GitLab).
        private async Task<Cena> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var negocio = $"sub-n-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, negocio, PapelAplicacao.AprovadorNegocio));
            ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B2", semFlag: false, DateTime.UtcNow.AddDays(-4)));
            var excluida = LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B3", semFlag: false, DateTime.UtcNow.AddDays(-9));
            excluida.Excluir("sub-x", "Caio <i>Souza</i>", "Fatia substituída por outra abordagem", DateTime.UtcNow).IsSuccess.Should().BeTrue();
            ctx.Add(excluida);
            await ctx.SaveChangesAsync(Ct);
            await ctx.MarcarDecididaAsync(c.Pipeline.Entrega.Id, Ct);

            _painel.Resultados[c.AplicacaoId.ToString()] = new ResultadoDoPainel(
                c.AplicacaoId.ToString(), SituacaoDoPainel.Ok, [Fatia("B2"), Fatia("B3"), Fatia("B4")], DateTimeOffset.UtcNow, false, null);
            return new Cena(c, negocio);
        }

        private static async Task<JsonElement> ItensAsync(HttpResponseMessage r)
        {
            r.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
            return doc.RootElement.GetProperty("itens").Clone();
        }

        private static string[] Codigos(JsonElement itens) => itens.EnumerateArray().Select(i => i.GetProperty("codigo").GetString()!).ToArray();

        [Fact, DisplayName("1: aba=aguardando traz a B2 com idadeDias e entregaId; prontas deixa de trazer B2 e B3 e mantém a B4")]
        public async Task Aguardando_e_prontas()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Negocio);
            var url = $"/api/v1/fatias?aplicacoes={c.Base.AplicacaoId}";

            var aguardando = await ItensAsync(await EnviarAsync(_ligada, HttpMethod.Get, url + "&aba=aguardando", sessao));
            var prontas = await ItensAsync(await EnviarAsync(_ligada, HttpMethod.Get, url + "&aba=prontas", sessao));

            Codigos(aguardando).Should().Equal("B2");
            var b2 = aguardando[0];
            b2.GetProperty("estado").GetString().Should().Be("aguardando-liberacao");
            b2.GetProperty("liberacao").GetProperty("estado").GetString().Should().Be("aguardando");
            b2.GetProperty("liberacao").GetProperty("idadeDias").GetInt32().Should().Be(4);
            b2.GetProperty("liberacao").GetProperty("entregaId").GetGuid().Should().Be(c.Base.Pipeline.Entrega.PublicId);
            b2.GetProperty("permissoes").GetProperty("podeLiberar").GetBoolean().Should().BeTrue();
            b2.GetProperty("permissoes").GetProperty("podeExcluir").GetBoolean().Should().BeTrue();
            Codigos(prontas).Should().Equal("B4");
            // Campo ausente ou nulo: a linha sem LiberacaoDaFatia não ganha `liberacao`.
            (!prontas[0].TryGetProperty("liberacao", out var semLiberacao) || semLiberacao.ValueKind == JsonValueKind.Null).Should().BeTrue();
        }

        [Fact, DisplayName("2: excluída só em todas, com quem excluiu e o motivo; Membro não pode liberar nem excluir; sem linha mantém o GitLab")]
        public async Task Todas_com_excluida_e_permissoes()
        {
            var c = await CenaAsync();
            var url = $"/api/v1/fatias?aplicacoes={c.Base.AplicacaoId}&aba=todas";

            var comoMembro = await ItensAsync(await EnviarAsync(_ligada, HttpMethod.Get, url, await SessaoAsync(_ligada, c.Base.Membro)));

            Codigos(comoMembro).Should().BeEquivalentTo("B2", "B3", "B4");
            var b3 = comoMembro.EnumerateArray().Single(i => i.GetProperty("codigo").GetString() == "B3");
            b3.GetProperty("estado").GetString().Should().Be("excluida");
            b3.GetProperty("liberacao").GetProperty("excluidaPor").GetString().Should().Be("Caio <i>Souza</i>");
            b3.GetProperty("liberacao").GetProperty("motivoExclusao").GetString().Should().Be("Fatia substituída por outra abordagem");
            var b2 = comoMembro.EnumerateArray().Single(i => i.GetProperty("codigo").GetString() == "B2");
            b2.GetProperty("permissoes").GetProperty("podeLiberar").GetBoolean().Should().BeFalse();
            b2.GetProperty("permissoes").GetProperty("podeExcluir").GetBoolean().Should().BeFalse();
            comoMembro.EnumerateArray().Single(i => i.GetProperty("codigo").GetString() == "B4").GetProperty("estado").GetString().Should().Be("pronta-para-entrega");
        }

        [Fact, DisplayName("18: Features:E7b desligada: abas novas dão 400 painel.aba-invalida e prontas segue como antes, sem liberacao")]
        public async Task Desligada()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_desligada, c.Negocio);
            var url = $"/api/v1/fatias?aplicacoes={c.Base.AplicacaoId}";

            var aba = await EnviarAsync(_desligada, HttpMethod.Get, url + "&aba=aguardando", sessao);
            var prontas = await ItensAsync(await EnviarAsync(_desligada, HttpMethod.Get, url + "&aba=prontas", sessao));

            aba.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            Codigos(prontas).Should().BeEquivalentTo("B2", "B3", "B4");
            prontas.EnumerateArray().Should().OnlyContain(i => i.GetProperty("estado").GetString() == "pronta-para-entrega");
        }
    }
}
