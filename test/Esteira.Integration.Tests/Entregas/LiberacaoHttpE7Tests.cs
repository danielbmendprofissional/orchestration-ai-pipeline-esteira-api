using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Entregas;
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
using NSubstitute;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.2 (critérios 4 a 6 e 17) na borda HTTP, com PostgreSQL real: POST /api/v1/entregas/{id}/liberacao, papéis, flag Features:E7 e o que a
    // decisão grava (flag do ambiente, Liberação da Fatia, Nota travada, Ação Liberar, decisão na Entrega).
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // E7.6: o leitor de divergência e as Ações ler-flags são globais (banco e filas divididos); estes testes não rodam em paralelo entre si
    public sealed class LiberacaoHttpE7Tests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Novo();
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public LiberacaoHttpE7Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            GitLabDaLiberacaoFalso.Configurar(_gitlab);
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string e7) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E7", e7);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IGitLab>();
                s.AddSingleton(_gitlab);
            });
        });

        private sealed record Cena(ExcecoesHttp.Cenario Base, string Negocio);

        private static string Url(Cena c) => $"/api/v1/entregas/{c.Base.Pipeline.Entrega.PublicId}/liberacao";

        private async Task<Cena> CenaAsync(bool publicada)
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var negocio = $"sub-n-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, negocio, PapelAplicacao.AprovadorNegocio));
            ctx.Add(PessoaEntity.Criar(negocio, "Negocio", $"{negocio}@x.com", Agora));
            ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B2", semFlag: false, Agora));
            ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B3", semFlag: true, Agora));
            ctx.Add(NotaDeEntregaEntity.Criar(c.Pipeline.Fluxo.Id, "B2", "Titulo", "Texto", Agora).Value);
            if (publicada)
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, Agora).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            }
            await ctx.SaveChangesAsync(Ct);
            return new Cena(c, negocio);
        }

        private async Task<EntregaEntity> EntregaNoBancoAsync(Cena c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<EntregaEntity>().AsNoTracking().SingleAsync(e => e.Id == c.Base.Pipeline.Entrega.Id, Ct);
        }

        [Fact, DisplayName("Features:E7 desligada: a rota responde 404")]
        public async Task Desligada()
        {
            var c = await CenaAsync(publicada: true);

            var r = await EnviarAsync(_desligada, HttpMethod.Post, Url(c), await SessaoAsync(_desligada, c.Negocio), new { fatias = Array.Empty<string>() });

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EntregaNoBancoAsync(c)).LiberacaoDecididaEm.Should().BeNull();
        }

        [Fact, DisplayName("4: sem papel na Aplicação 404; Membro e Publicador 403; nada decidido")]
        public async Task Papeis()
        {
            var c = await CenaAsync(publicada: true);

            var semPapel = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), await SessaoAsync(_ligada, "sub-ninguem"), new { fatias = new[] { "B2" } });
            var membro = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), await SessaoAsync(_ligada, c.Base.Membro), new { fatias = new[] { "B2" } });
            var publicador = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), await SessaoAsync(_ligada, c.Base.Publicador), new { fatias = new[] { "B2" } });

            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            membro.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            publicador.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await EntregaNoBancoAsync(c)).LiberacaoDecididaEm.Should().BeNull();
        }

        [Fact, DisplayName("6: Entrega com a prd ainda não concluida: 409 liberacao.entrega-nao-publicada, nada gravado")]
        public async Task NaoPublicada()
        {
            var c = await CenaAsync(publicada: false);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), await SessaoAsync(_ligada, c.Negocio), new { fatias = new[] { "B2" } });

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(r)).Should().Be("liberacao.entrega-nao-publicada");
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<FlagDoAmbienteEntity>().CountAsync(f => f.ProjetoId == c.Base.Pipeline.Projeto.Id, Ct)).Should().Be(0);
            (await EntregaNoBancoAsync(c)).LiberacaoDecididaEm.Should().BeNull();
        }

        [Fact, DisplayName("7: Fatia sem flag na lista: 422 liberacao.fatia-invalida")]
        public async Task FatiaInvalida()
        {
            var c = await CenaAsync(publicada: true);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), await SessaoAsync(_ligada, c.Negocio), new { fatias = new[] { "B3" } });

            r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(r)).Should().Be("liberacao.fatia-invalida");
            (await EntregaNoBancoAsync(c)).LiberacaoDecididaEm.Should().BeNull();
        }

        [Fact, DisplayName("5: lista vazia: 202, decisão gravada, Entrega concluida e encerrada, sem Ação nem flag")]
        public async Task ListaVazia()
        {
            var c = await CenaAsync(publicada: true);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), await SessaoAsync(_ligada, c.Negocio), new { fatias = Array.Empty<string>() });

            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await JsonAsync(r))["estado"]!.GetValue<string>().Should().Be("concluida");
            var entrega = await EntregaNoBancoAsync(c);
            (entrega.LiberacaoDecididaEm is not null, entrega.LiberacaoDecididaPorSub, entrega.Situacao).Should().Be((true, c.Negocio, SituacaoEntrega.Encerrada));
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<AcaoBotEntity>().CountAsync(a => a.AplicacaoId == c.Base.Id && a.Tipo == TipoAcaoBot.Liberar, Ct)).Should().Be(0);
            (await ctx.Set<FlagDoAmbienteEntity>().CountAsync(f => f.ProjetoId == c.Base.Pipeline.Projeto.Id, Ct)).Should().Be(0);
            (await ctx.Set<NotaDeEntregaEntity>().SingleAsync(n => n.FluxoId == c.Base.Pipeline.Fluxo.Id, Ct)).TravadaEm.Should().BeNull();
        }

        [Fact, DisplayName("4: Liberar B2: 202 e grava flag ligado/aplicando, Fatia liberando, Nota travada, decisão e Ação Liberar; 2ª decisão 409 liberacao.ja-decidida")]
        public async Task LiberaB2()
        {
            var c = await CenaAsync(publicada: true);
            var sessao = await SessaoAsync(_ligada, c.Negocio);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), sessao, new { fatias = new[] { "B2" } });

            r.StatusCode.Should().Be(HttpStatusCode.Accepted);
            var json = await JsonAsync(r);
            json["estado"]!.GetValue<string>().Should().Be("em-andamento");
            json["fatias"]!.AsArray().Select(x => x!.GetValue<string>()).Should().Equal("B2");

            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var flag = await ctx.Set<FlagDoAmbienteEntity>().AsNoTracking().SingleAsync(f => f.ProjetoId == c.Base.Pipeline.Projeto.Id, Ct);
                (flag.CodigoFatia, flag.Ligado, flag.Estado, flag.AtualizadoPorSub).Should().Be(("B2", true, EstadoDoFlag.Aplicando, c.Negocio));
                var lib = await ctx.Set<LiberacaoDaFatiaEntity>().AsNoTracking().SingleAsync(l => l.AplicacaoId == c.Base.Id && l.CodigoFatia == "B2", Ct);
                (lib.Estado, lib.DecididaPorSub).Should().Be((EstadoLiberacao.Liberando, c.Negocio));
                lib.DecididaPorNome.Should().NotBeNullOrWhiteSpace();
                var acao = await ctx.Set<AcaoBotEntity>().AsNoTracking().SingleAsync(a => a.AplicacaoId == c.Base.Id && a.Tipo == TipoAcaoBot.Liberar, Ct);
                (acao.ProjetoId, acao.FluxoId, acao.Comentario, acao.DependeDeAcaoId).Should().Be((c.Base.Pipeline.Projeto.Id, (long?)c.Base.Pipeline.Fluxo.Id, "B2", (long?)null));
                (await ctx.Set<NotaDeEntregaEntity>().AsNoTracking().SingleAsync(n => n.FluxoId == c.Base.Pipeline.Fluxo.Id, Ct)).TravadaEm.Should().NotBeNull();
            }
            (await EntregaNoBancoAsync(c)).LiberacaoDecididaEm.Should().NotBeNull();

            var outra = await EnviarAsync(_ligada, HttpMethod.Post, Url(c), sessao, new { fatias = Array.Empty<string>() });
            outra.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(outra)).Should().Be("liberacao.ja-decidida");
        }
    }
}
