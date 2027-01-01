using System.Text.Json.Nodes;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E7b.4 na borda HTTP, com PostgreSQL real: POST /api/v1/aplicacoes/{id}/fatias/{codigo}/excluir, Features:E7b, papéis, erros e o que grava.
    [Trait("Fatia", "E7b")]
    [Collection("LeitorDeFlags")]
    public sealed class ExcluirHttpE7bTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public ExcluirHttpE7bTests(ApiDeTeste api, InfraestruturaFixture infra)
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

        private static string Excluir(Cena c, string fatia = "B2") => $"/api/v1/aplicacoes/{c.Base.AplicacaoId}/fatias/{fatia}/excluir";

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

        private const string Motivo = "Fatia substituída por outra abordagem";

        [Fact, DisplayName("Features:E7b desligada: Excluir responde 404 e nada muda")]
        public async Task Desligada()
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_desligada, HttpMethod.Post, Excluir(c), await SessaoAsync(_desligada, c.Negocio), new { motivo = Motivo });

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EstadoAsync(c)).Liberacao.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("14: sem papel (ou Aplicação inexistente) 404; Membro 403; nada muda")]
        public async Task Papeis()
        {
            var c = await CenaAsync();

            var semPapel = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(c), await SessaoAsync(_ligada, "sub-ninguem"), new { motivo = Motivo });
            var inexistente = await EnviarAsync(_ligada, HttpMethod.Post, $"/api/v1/aplicacoes/{Guid.NewGuid()}/fatias/B2/excluir", await SessaoAsync(_ligada, c.Negocio), new { motivo = Motivo });
            var membro = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(c), await SessaoAsync(_ligada, c.Base.Membro), new { motivo = Motivo });

            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            inexistente.StatusCode.Should().Be(HttpStatusCode.NotFound);
            membro.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await EstadoAsync(c)).Liberacao.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("11: liberada 409 liberacao.fatia-nao-aguarda; sem flag 422 liberacao.fatia-invalida; motivo ausente ou curto 400 exclusao.motivo-invalido")]
        public async Task Recusas()
        {
            var liberada = await CenaAsync(liberada: true);
            var semFlag = await CenaAsync(semFlag: true);
            var c = await CenaAsync();

            var r409 = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(liberada), await SessaoAsync(_ligada, liberada.Negocio), new { motivo = Motivo });
            var r422 = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(semFlag), await SessaoAsync(_ligada, semFlag.Negocio), new { motivo = Motivo });
            var ausente = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(c), await SessaoAsync(_ligada, c.Negocio), new { });
            var curto = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(c), await SessaoAsync(_ligada, c.Negocio), new { motivo = "curto" });

            (r409.StatusCode, await CodigoAsync(r409)).Should().Be((HttpStatusCode.Conflict, "liberacao.fatia-nao-aguarda"));
            (r422.StatusCode, await CodigoAsync(r422)).Should().Be((HttpStatusCode.UnprocessableEntity, "liberacao.fatia-invalida"));
            foreach (var r in new[] { ausente, curto })
                (r.StatusCode, await CodigoAsync(r)).Should().Be((HttpStatusCode.BadRequest, "exclusao.motivo-invalido"));
            (await EstadoAsync(c)).Liberacao.Estado.Should().Be(EstadoLiberacao.Aguardando);
        }

        [Fact, DisplayName("Sem Fatia sobrando, a Entrega mostra excluida, com quem, quando e por quê")]
        public async Task EntregaExcluida()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Negocio);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Base.Id, c.Base.Pipeline.Entrega.Id, "B3", false, Agora));
                await ctx.SaveChangesAsync(Ct);
            }
            // Com a B3 ainda de pé, a Entrega não é "excluida".
            foreach (var fatia in new[] { "B2", "B3" })
                (await EnviarAsync(_ligada, HttpMethod.Post, Excluir(c, fatia), sessao, new { motivo = Motivo })).StatusCode.Should().Be(HttpStatusCode.OK);

            var r = await EnviarAsync(_ligada, HttpMethod.Get, $"/api/v1/entregas/{c.Base.Pipeline.Entrega.PublicId}", sessao);

            var entrega = JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!;
            entrega["estado"]!.GetValue<string>().Should().Be("excluida");
            var liberacao = entrega["fluxos"]![0]!["fatias"]![0]!["liberacao"]!;
            liberacao["estado"]!.GetValue<string>().Should().Be("excluida");
            liberacao["excluidaPor"]!.GetValue<string>().Should().Be("Dev Teste");
            liberacao["motivoDaExclusao"]!.GetValue<string>().Should().Be(Motivo);
            liberacao["excluidaEm"].Should().NotBeNull();
        }

        [Fact, DisplayName("10: Aprovador de negócio exclui: 200 {codigoFatia, estado}, Fatia excluida com motivo e nome, nenhum flag nem Ação; o 2º comando é 409")]
        public async Task Exclui()
        {
            var c = await CenaAsync();
            var sessao = await SessaoAsync(_ligada, c.Negocio);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(c), sessao, new { motivo = Motivo });

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var json = await JsonAsync(r);
            (json["codigoFatia"]!.GetValue<string>(), json["estado"]!.GetValue<string>()).Should().Be(("B2", "excluida"));
            var (lib, flags, acoes) = await EstadoAsync(c);
            (lib.Estado, lib.MotivoExclusao, lib.ExcluidaPorSub, lib.ExcluidaEm is not null).Should().Be((EstadoLiberacao.Excluida, Motivo, c.Negocio, true));
            flags.Should().BeEmpty();
            acoes.Should().BeEmpty();

            var outra = await EnviarAsync(_ligada, HttpMethod.Post, Excluir(c), sessao, new { motivo = Motivo });
            (outra.StatusCode, await CodigoAsync(outra)).Should().Be((HttpStatusCode.Conflict, "liberacao.fatia-nao-aguarda"));
        }
    }
}
