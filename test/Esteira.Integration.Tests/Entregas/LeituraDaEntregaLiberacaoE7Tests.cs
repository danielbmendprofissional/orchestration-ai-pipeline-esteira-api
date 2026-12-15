using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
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
using Esteira.Application.Interfaces.Integracoes;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E7.6 (critérios 22 e 24) na borda HTTP, com PostgreSQL real: GET /api/v1/entregas/{id} com os campos da Liberação (Features:E7) e a leitura
    // da E5 com a flag desligada.
    [Trait("Fatia", "E7")]
    [Collection("LeitorDeFlags")] // E7.6: o leitor de divergência e as Ações ler-flags são globais (banco e filas divididos); estes testes não rodam em paralelo entre si
    public sealed class LeituraDaEntregaLiberacaoE7Tests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public LeituraDaEntregaLiberacaoE7Tests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = Com(api, "true");
            _desligada = Com(api, "");
        }

        // Os hosts de ApiDeTeste dividem as filas: este também pode consumir a Ação de outro teste, então o IGitLab falso responde igual ao dos demais.
        private readonly IGitLab _gitlab = GitLabDaLiberacaoFalso.Configurar(Substitute.For<IGitLab>());

        private WebApplicationFactory<Program> Com(ApiDeTeste api, string e7) => api.WithWebHostBuilder(b =>
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", "true");
            b.UseSetting("Features:E7", e7);
            b.ConfigureTestServices(s =>
            {
                SemLeitorPeriodicoDeFlags.Remover(s);
                s.RemoveAll<IGitLab>();
                s.AddSingleton(_gitlab);
            });
        });

        private sealed record Cena(ExcecoesHttp.Cenario Base, string Negocio);

        private static string Url(Cena c) => $"/api/v1/entregas/{c.Base.Pipeline.Entrega.PublicId}";

        // Entrega publicada (prd concluida); B2 já liberada (flag ligado e aplicado, divergente), B3 aguardando, B9 sem flag liberada.
        private async Task<Cena> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            var negocio = $"sub-n-{Guid.NewGuid():N}";
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            ctx.Add(PapelAplicacaoEntity.Criar(c.Id, negocio, PapelAplicacao.AprovadorNegocio));
            ctx.Add(PessoaEntity.Criar(negocio, "Negocio", $"{negocio}@x.com", Agora));
            ctx.Add(PessoaEntity.Criar(c.Publicador, "Publicador", $"{c.Publicador}@x.com", Agora));
            var b2 = LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B2", semFlag: false, Agora);
            b2.Decidir(negocio, "Negocio", Agora).IsSuccess.Should().BeTrue();
            b2.MarcarLiberada(Agora).IsSuccess.Should().BeTrue();
            ctx.Add(b2);
            ctx.Add(LiberacaoDaFatiaEntity.Criar(c.Id, c.Pipeline.Entrega.Id, "B3", semFlag: false, Agora));
            var flag = FlagDoAmbienteEntity.Criar(c.Pipeline.Projeto.Id, "B2", true, negocio, Agora);
            flag.MarcarAplicado(Agora);
            ctx.Add(flag);
            ctx.Add(DivergenciaDeFlagEntity.Criar(c.Pipeline.Projeto.Id, "B2", ValorDoFlag.Ligado, ValorDoFlag.Desligado, Agora));
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            fluxo.Etapa(EtapaDoFluxo.Prd).IniciarExecucao(9001, Agora).IsSuccess.Should().BeTrue();
            fluxo.Etapa(EtapaDoFluxo.Prd).AplicarStatusDaPipeline("success", Agora.AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
            return new Cena(c, negocio);
        }

        [Fact, DisplayName("24: Features:E7 ligada: estado, vezDe, Fatia liberacao, Fluxo flagsDeProducao com divergente e permissoes novas")]
        public async Task Ligada()
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_ligada, HttpMethod.Get, Url(c), await SessaoAsync(_ligada, c.Negocio));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var corpo = await JsonAsync(r);
            (corpo["estado"]!.GetValue<string>(), corpo["vezDe"]!.GetValue<string>()).Should().Be(("publicada-aguardando-liberacao", "aprovador-de-negocio"));
            var fluxo = corpo["fluxos"]![0]!;
            var b2 = fluxo["fatias"]!.AsArray().Single(f => f!["codigo"]!.GetValue<string>() == "B2")!["liberacao"]!;
            (b2["estado"]!.GetValue<string>(), b2["semFlag"]!.GetValue<bool>(), b2["decididaPor"]!.GetValue<string>(), b2["autoaprovacao"]!.GetValue<bool>())
                .Should().Be(("liberada", false, "Negocio", false));
            var flag = fluxo["flagsDeProducao"]!.AsArray().Single()!;
            (flag["fatia"]!.GetValue<string>(), flag["ligado"]!.GetValue<bool>(), flag["estado"]!.GetValue<string>(), flag["divergente"]!.GetValue<bool>())
                .Should().Be(("B2", true, "aplicado", true));
            var p = fluxo["permissoes"]!;
            (p["podeLiberar"]!.GetValue<bool>(), p["podeDesligar"]!.GetValue<bool>(), p["podeReaplicar"]!.GetValue<bool>()).Should().Be((true, true, true));
        }

        [Fact, DisplayName("24: o Publicador lê podeLiberar false e podeDesligar/podeReaplicar true (mesmos papéis das rotas)")]
        public async Task Publicador()
        {
            var c = await CenaAsync();

            var corpo = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, Url(c), await SessaoAsync(_ligada, c.Base.Publicador)));

            var p = corpo["fluxos"]![0]!["permissoes"]!;
            (p["podeLiberar"]!.GetValue<bool>(), p["podeDesligar"]!.GetValue<bool>(), p["podeReaplicar"]!.GetValue<bool>()).Should().Be((false, true, true));
        }

        [Fact, DisplayName("22: Features:E7 desligada: leitura 200 como na E5, sem os campos novos, e nada gravado pela leitura")]
        public async Task Desligada()
        {
            var c = await CenaAsync();

            var r = await EnviarAsync(_desligada, HttpMethod.Get, Url(c), await SessaoAsync(_desligada, c.Negocio));

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var corpo = await JsonAsync(r);
            (corpo["estado"]!.GetValue<string>(), corpo["vezDe"]).Should().Be(("em-andamento", null));
            var fluxo = corpo["fluxos"]![0]!;
            fluxo.AsObject().ContainsKey("flagsDeProducao").Should().BeFalse();
            fluxo["fatias"]!.AsArray().Should().OnlyContain(f => !f!.AsObject().ContainsKey("liberacao"));
            var p = fluxo["permissoes"]!.AsObject();
            new[] { "podeLiberar", "podeDesligar", "podeReaplicar" }.Should().OnlyContain(k => !p.ContainsKey(k));
            var reexecutar = await EnviarAsync(_desligada, HttpMethod.Post, $"{Url(c)}/fatias/B2/liberacao/reexecutar", await SessaoAsync(_desligada, c.Negocio), null);
            reexecutar.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<AcaoBotEntity>().CountAsync(a => a.AplicacaoId == c.Base.Id, Ct)).Should().Be(0);
        }
    }
}
