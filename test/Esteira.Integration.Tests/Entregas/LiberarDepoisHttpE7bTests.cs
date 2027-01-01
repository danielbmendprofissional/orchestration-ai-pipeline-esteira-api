using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Esteira.Data.Fatias;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E7b.2 na borda HTTP, com PostgreSQL real: POST /api/v1/aplicacoes/{id}/fatias/{codigo}/liberar, Features:E7b, papéis, erros e o que grava.
    [Trait("Fatia", "E7b")]
    [Collection("LeitorDeFlags")]
    public sealed class LiberarDepoisHttpE7bTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public LiberarDepoisHttpE7bTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            GitLabDaLiberacaoFalso.Configurar(_gitlab);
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
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IGitLab>();
                s.AddSingleton(_gitlab);
            });
        });

        private sealed record Cena(ExcecoesHttp.Cenario Base, string Negocio);

        private static string Liberar(Cena c, string fatia = "B2") => $"/api/v1/aplicacoes/{c.Base.AplicacaoId}/fatias/{fatia}/liberar";

        // B2 aguardando (com ou sem flag) numa Entrega já publicada; um Aprovador de negócio na Aplicação.
        private async Task<Cena> CenaAsync(bool semFlag = false, bool liberada = false)
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var negocio = $"sub-n-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, negocio, PapelAplicacao.AprovadorNegocio));
            ctx.Add(PessoaEntity.Criar(negocio, "Negocio", $"{negocio}@x.com", Agora));
            var lib = LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B2", semFlag, Agora);
            if (liberada)
            {
                lib.Decidir("sub-0", "Outro", Agora).IsSuccess.Should().BeTrue();
                lib.MarcarLiberada(Agora).IsSuccess.Should().BeTrue();
            }
            ctx.Add(lib);
            await ctx.SaveChangesAsync(Ct);
            await ctx.MarcarDecididaAsync(c.Pipeline.Entrega.Id, Ct);
            return new Cena(c, negocio);
        }

        private async Task<(LiberacaoDaFatiaEntity Liberacao, List<FlagDoAmbienteEntity> Flags, List<AcaoBotEntity> Acoes)> EstadoAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var lib = await ctx.Set<LiberacaoDaFatiaEntity>().AsNoTracking().SingleAsync(l => l.AplicacaoId == c.Base.Id && l.CodigoFatia == "B2", Ct);
            var flags = await ctx.Set<FlagDoAmbienteEntity>().AsNoTracking().Where(f => f.CodigoFatia == "B2" && f.ProjetoId == c.Base.Pipeline.Projeto.Id).ToListAsync(Ct);
            var acoes = await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.AplicacaoId == c.Base.Id).ToListAsync(Ct);
            return (lib, flags, acoes);
        }

        [Fact, DisplayName("Features:E7b desligada: Liberar depois responde 404 e nada muda")]
        public async Task Desligada()
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_desligada, HttpMethod.Post, Liberar(c), await SessaoAsync(_desligada, c.Negocio), new { });

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            var (lib, flags, _) = await EstadoAsync(c);
            lib.Estado.Should().Be(EstadoLiberacao.Aguardando);
            flags.Should().BeEmpty();
        }

        [Fact, DisplayName("sem papel (ou Aplicação inexistente) 404; Membro e Publicador 403; nada muda")]
        public async Task Papeis()
        {
            var c = await CenaAsync();

            var semPapel = await EnviarAsync(_ligada, HttpMethod.Post, Liberar(c), await SessaoAsync(_ligada, "sub-ninguem"), new { });
            var inexistente = await EnviarAsync(_ligada, HttpMethod.Post, $"/api/v1/aplicacoes/{Guid.NewGuid()}/fatias/B2/liberar", await SessaoAsync(_ligada, c.Negocio), new { });
            var membro = await EnviarAsync(_ligada, HttpMethod.Post, Liberar(c), await SessaoAsync(_ligada, c.Base.Membro), new { });

            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            inexistente.StatusCode.Should().Be(HttpStatusCode.NotFound);
            membro.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await EstadoAsync(c)).Liberacao.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("6: Fatia fora de aguardando: 409 liberacao.fatia-nao-aguarda; sem flag: 422 liberacao.fatia-invalida")]
        public async Task EstadosInvalidos()
        {
            var liberada = await CenaAsync(liberada: true);
            var semFlag = await CenaAsync(semFlag: true);

            var r409 = await EnviarAsync(_ligada, HttpMethod.Post, Liberar(liberada), await SessaoAsync(_ligada, liberada.Negocio), new { });
            var r422 = await EnviarAsync(_ligada, HttpMethod.Post, Liberar(semFlag), await SessaoAsync(_ligada, semFlag.Negocio), new { });

            r409.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(r409)).Should().Be("liberacao.fatia-nao-aguarda");
            r422.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(r422)).Should().Be("liberacao.fatia-invalida");
        }

        [Fact, DisplayName("a Entrega concluída volta para Abertas enquanto o flag é ligado, com o que está em execução")]
        public async Task ConcluidaVoltaParaAbertas()
        {
            var c = await CenaAsync();
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var entrega = await ctx.Set<EntregaEntity>().SingleAsync(e => e.Id == c.Base.Pipeline.Entrega.Id, Ct);
                ctx.Entry(entrega).Property(e => e.Situacao).CurrentValue = SituacaoEntrega.Encerrada;
                await ctx.SaveChangesAsync(Ct);
            }
            var comLista = _ligada.WithWebHostBuilder(b => b.UseSetting("Features:E1c", "true"));
            var sessao = await SessaoAsync(comLista, c.Negocio);
            async Task<System.Text.Json.Nodes.JsonArray> ListaAsync(string grupo)
                => (await JsonAsync(await EnviarAsync(comLista, HttpMethod.Get, $"/api/v1/entregas?grupo={grupo}&aplicacaoId={c.Base.AplicacaoId}", sessao))).AsArray();

            (await ListaAsync("abertas")).Should().BeEmpty();
            (await EnviarAsync(comLista, HttpMethod.Post, Liberar(c), sessao, new { })).StatusCode.Should().Be(HttpStatusCode.Accepted);

            (await ListaAsync("abertas")).Should().ContainSingle().Which!["flag"]!.GetValue<string>().Should().Be("ligando");
            (await ListaAsync("concluidas")).Should().BeEmpty();
        }

        [Fact, DisplayName("3: Aprovador de negócio libera: 202 {codigoFatia, estado}, flag ligado e aplicando, Fatia liberando com LiberadaDepois e Ação AplicarFlags; o 2º comando é 409")]
        public async Task Libera()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Negocio);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Liberar(c), sessao, new { });

            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var json = await JsonAsync(r);
            (json["codigoFatia"]!.GetValue<string>(), json["estado"]!.GetValue<string>()).Should().Be(("B2", "liberando"));
            var (lib, flags, acoes) = await EstadoAsync(c);
            (lib.Estado, lib.LiberadaDepois).Should().Be((EstadoLiberacao.Liberando, true));
            var flag = flags.Should().ContainSingle().Subject;
            (flag.Ligado, flag.Estado).Should().Be((true, EstadoDoFlag.Aplicando));
            acoes.Should().ContainSingle(a => a.Tipo == TipoAcaoBot.AplicarFlags).And.NotContain(a => a.Tipo == TipoAcaoBot.Liberar);

            // O Painel leva a pipeline da ação para a Fatia em "liberando".
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                (await ctx.Set<AcaoBotEntity>().SingleAsync(a => a.AplicacaoId == c.Base.Id, Ct)).RegistrarPipeline(987);
                await ctx.SaveChangesAsync(Ct);
            }
            await using (var leitura = ContextoDoCadastro.NovoLeitura(_infra))
            {
                var painel = await new LiberacoesDoPainelQuery(leitura).ListarAsync([c.Base.AplicacaoId], Ct);
                var linha = painel[c.Base.AplicacaoId].Single(l => l.CodigoFatia == "B2");
                (linha.PipelineId, linha.ProjetoCaminho).Should().Be((987L, c.Base.Pipeline.Projeto.Caminho));
            }

            var outra = await EnviarAsync(_ligada, HttpMethod.Post, Liberar(c), sessao, new { });
            outra.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(outra)).Should().Be("liberacao.fatia-nao-aguarda");
        }
    }
}
