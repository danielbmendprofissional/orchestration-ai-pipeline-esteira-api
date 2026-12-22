using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Excecoes;
using Esteira.Integration.Tests.Http;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using static Esteira.Integration.Tests.Excecoes.ExcecoesHttp;

namespace Esteira.Integration.Tests.Entregas
{
    // E4.5 (critérios 15, 20 e 21) na borda HTTP: PostgreSQL real, sessão simulada. As rotas novas (Substituir, Reexecutar) só existem com Features:E4.
    [Trait("Fatia", "E4")]
    [Trait("Fatia", "X6")]
    public sealed class OrquestracaoRotasHttpTests : IClassFixture<ApiDeTeste>
    {
        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;

        public OrquestracaoRotasHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = api.WithWebHostBuilder(b => Config(b, "true"));
            _desligada = api.WithWebHostBuilder(b => Config(b, ""));
        }

        private static void Config(Microsoft.AspNetCore.Hosting.IWebHostBuilder b, string e4)
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", "true");
            b.UseSetting("Features:E4", e4);
        }

        private static string Base(ExcecoesHttp.Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}";

        // Quem decide precisa de Pessoa registrada (o ator da Ação do bot); o CriarAsync só cria os papéis.
        private async Task<ExcecoesHttp.Cenario> CenaAsync()
        {
            var c = await new ExcecoesHttp(_infra).CriarAsync();
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            foreach (var sub in new[] { c.Aprovador, c.Publicador })
                ctx.Add(PessoaEntity.Criar(sub, "Pessoa de teste", $"{sub}@x.com", Agora));
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        // A Etapa falhou por pipeline (o que o webhook deixaria).
        private async Task FalharEtapaAsync(ExcecoesHttp.Cenario c, EtapaDoFluxo etapa)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
            var e = fluxo.Etapa(etapa);
            e.IniciarExecucao(4711, Agora.AddMinutes(-20)).IsSuccess.Should().BeTrue();
            e.AplicarStatusDaPipeline("failed", Agora.AddMinutes(-10)).IsSuccess.Should().BeTrue();
            await ctx.SaveChangesAsync(Ct);
        }

        [Theory, DisplayName("20: Features:E4 desligada: Substituir e Reexecutar respondem 404 e nada é gravado")]
        [InlineData("/substituir")]
        [InlineData("/etapas/qa/reexecutar")]
        public async Task FlagDesligada(string rota)
        {
            var c = await CenaAsync();
            await FalharEtapaAsync(c, EtapaDoFluxo.Qa);

            var r = await EnviarAsync(_desligada, HttpMethod.Post, Base(c) + rota, await SessaoAsync(_desligada, c.Aprovador), new { });

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.FluxoId == c.Pipeline.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct))
                .TentativasDeDisparo.Should().Be(0);
            (await ctx.Set<AcaoBotEntity>().CountAsync(a => a.FluxoId == c.Pipeline.Fluxo.Id && a.Tipo == TipoAcaoBot.Reexecutar, Ct)).Should().Be(0);
        }

        [Fact, DisplayName("15: Aprovador técnico reexecuta o qa falhou: 204, tentativa 1 e a Ação reexecutar gravada")]
        public async Task ReexecutaOQa()
        {
            var c = await CenaAsync();
            await FalharEtapaAsync(c, EtapaDoFluxo.Qa);

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/etapas/qa/reexecutar", await SessaoAsync(_ligada, c.Aprovador), new { });

            r.StatusCode.Should().Be(HttpStatusCode.NoContent);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.FluxoId == c.Pipeline.Fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct))
                .TentativasDeDisparo.Should().Be(1);
            var acao = await ctx.Set<AcaoBotEntity>().AsNoTracking().SingleAsync(a => a.FluxoId == c.Pipeline.Fluxo.Id && a.Tipo == TipoAcaoBot.Reexecutar, Ct);
            acao.ChaveIdempotencia.Should().Be($"{c.Id}:{c.Pipeline.Fluxo.Id}:reexecutar:qa:1");
        }

        [Fact, DisplayName("15: Publicador não reexecuta o qa (403); pessoa sem papel recebe 404; Etapa que não falhou recebe 409 etapa.reexecucao-invalida")]
        public async Task PermissoesEEstado()
        {
            var c = await CenaAsync();
            await FalharEtapaAsync(c, EtapaDoFluxo.Qa);

            var publicador = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/etapas/qa/reexecutar", await SessaoAsync(_ligada, c.Publicador), new { });
            var semPapel = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/etapas/qa/reexecutar", await SessaoAsync(_ligada, c.Outro), new { });
            var hml = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/etapas/hml/reexecutar", await SessaoAsync(_ligada, c.Aprovador), new { });

            publicador.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            hml.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(hml)).Should().Be("etapa.reexecucao-invalida");
        }

        [Fact, DisplayName("21: Fluxo na fila do hml: a leitura traz em-fila, posição, ocupadoPor, Deploys por Destino e podeSubstituir só para o Publicador")]
        public async Task LeituraDoFluxoEmFila()
        {
            var c = await CenaAsync();
            var ocupante = await CenaAsync();
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var fluxo = c.Pipeline.Fluxo;
                var reserva = OcupacaoAmbienteEntity.Reservar(null, fluxo.ProjetoId, AmbienteDeploy.Hml, ocupante.Pipeline.Fluxo.Id, Agora).Value!;
                ctx.Add(reserva);
                ctx.Add(FilaAmbienteEntity.Entrar(reserva, [], fluxo.ProjetoId, AmbienteDeploy.Hml, fluxo.Id, Agora).Value!);
                var qa = await ctx.Set<EtapaFluxoEntity>().SingleAsync(e => e.FluxoId == fluxo.Id && e.Etapa == EtapaDoFluxo.Qa, Ct);
                var deploy = DeployEntity.Criar(qa.Id, "cluster-a", 0, Agora).Value;
                ctx.Add(deploy);
                await ctx.SaveChangesAsync(Ct);
            }
            var url = $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}";

            var publicador = (await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, url, await SessaoAsync(_ligada, c.Publicador))))["fluxos"]![0]!;
            var aprovador = (await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, url, await SessaoAsync(_ligada, c.Aprovador))))["fluxos"]![0]!;

            publicador["estado"]!.GetValue<string>().Should().Be("em-fila");
            publicador["posicaoNaFila"]!.GetValue<int>().Should().Be(1);
            publicador["ocupadoPor"]!.GetValue<Guid>().Should().Be(ocupante.Pipeline.Fluxo.PublicId);
            publicador["permissoes"]!["podeSubstituir"]!.GetValue<bool>().Should().BeTrue();
            aprovador["permissoes"]!["podeSubstituir"]!.GetValue<bool>().Should().BeFalse();
            var qaJson = publicador["etapas"]!.AsArray().Single(e => e!["etapa"]!.GetValue<string>() == "qa")!;
            qaJson["deploys"]!.AsArray().Select(d => $"{d!["destino"]}:{d["estado"]}").Should().Equal("cluster-a:executando");
        }

        [Fact, DisplayName("21: a leitura da Entrega traz estado do Fluxo, tentativas, Deploys e os botões novos conforme o papel")]
        public async Task LeituraDaEntrega()
        {
            var c = await CenaAsync();
            await FalharEtapaAsync(c, EtapaDoFluxo.Qa);
            var aprovador = await SessaoAsync(_ligada, c.Aprovador);
            var url = $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}";
            (await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/etapas/qa/reexecutar", aprovador, new { })).StatusCode.Should().Be(HttpStatusCode.NoContent);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                // X6: com a Ação em curso a leitura nega o Reexecutar; ela falha para a trava soltar.
                var acao = await ctx.Set<AcaoBotEntity>().OrderByDescending(x => x.Id).FirstAsync(x => x.Tipo == TipoAcaoBot.Reexecutar, Ct);
                acao.Iniciar(Agora).IsSuccess.Should().BeTrue();
                acao.Falhar("gitlab.indisponivel", Agora).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            var tecnico = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, url, aprovador));
            var publicador = await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, url, await SessaoAsync(_ligada, c.Publicador)));
            var desligada = await JsonAsync(await EnviarAsync(_desligada, HttpMethod.Get, url, await SessaoAsync(_desligada, c.Aprovador)));

            var fluxo = tecnico["fluxos"]![0]!;
            fluxo["estado"]!.GetValue<string>().Should().Be("bloqueada-ou-falha");
            fluxo["posicaoNaFila"].Should().BeNull();
            fluxo["ocupadoPor"].Should().BeNull();
            fluxo["superadoPor"].Should().BeNull();
            fluxo["permissoes"]!["podeReexecutar"]!.GetValue<bool>().Should().BeTrue();
            fluxo["permissoes"]!["podeSubstituir"]!.GetValue<bool>().Should().BeFalse();
            var qa = fluxo["etapas"]!.AsArray().Single(e => e!["etapa"]!.GetValue<string>() == "qa")!;
            qa["podeReexecutar"]!.GetValue<bool>().Should().BeTrue();
            qa["tentativas"]!.GetValue<int>().Should().Be(1);
            qa["deploys"]!.AsArray().Should().BeEmpty();
            publicador["fluxos"]![0]!["permissoes"]!["podeReexecutar"]!.GetValue<bool>().Should().BeFalse();
            desligada["fluxos"]![0]!["permissoes"]!["podeReexecutar"]!.GetValue<bool>().Should().BeFalse();
        }

        private async Task<string> MorAsync()
        {
            var sub = $"sub-mor-{Guid.NewGuid():N}";
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(PessoaEntity.Criar(sub, "Mor de teste", $"{sub}@x.com", Agora));
                await ctx.SaveChangesAsync(Ct);
            }
            return await SessaoAsync(_ligada, sub, "mor");
        }

        [Theory, DisplayName("E4 review r9: reconstruir:true na prd: Publicador puro e Aprovador técnico puro recebem 403 (sem Ação gravada); MOR recebe 204 e a Ação reconstrói a imagem")]
        [InlineData("publicador", HttpStatusCode.Forbidden)]
        [InlineData("aprovador", HttpStatusCode.Forbidden)]
        [InlineData("mor", HttpStatusCode.NoContent)]
        public async Task ReconstruirNaPrd(string quem, HttpStatusCode esperado)
        {
            var c = await CenaAsync();
            await FalharEtapaAsync(c, EtapaDoFluxo.Prd);
            var sessao = quem switch
            {
                "publicador" => await SessaoAsync(_ligada, c.Publicador),
                "aprovador" => await SessaoAsync(_ligada, c.Aprovador),
                _ => await MorAsync()
            };

            var r = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/etapas/prd/reexecutar", sessao, new { reconstruir = true });

            r.StatusCode.Should().Be(esperado);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var acoes = await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.FluxoId == c.Pipeline.Fluxo.Id && a.Tipo == TipoAcaoBot.Reexecutar).ToListAsync(Ct);
            if (esperado == HttpStatusCode.NoContent)
                acoes.Should().ContainSingle().Which.Comentario.Should().Be("reconstruir-imagem");
            else
                acoes.Should().BeEmpty();
        }

        [Fact, DisplayName("E4 review r9: reconstruir:true no qa pelo Aprovador técnico é 204; sem corpo nenhum o Reexecutar segue funcionando (204)")]
        public async Task ReconstruirNoQaESemCorpo()
        {
            var c = await CenaAsync();
            await FalharEtapaAsync(c, EtapaDoFluxo.Qa);
            var aprovador = await SessaoAsync(_ligada, c.Aprovador);

            var semCorpo = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/etapas/qa/reexecutar", aprovador);

            semCorpo.StatusCode.Should().Be(HttpStatusCode.NoContent);
            var c2 = await CenaAsync();
            await FalharEtapaAsync(c2, EtapaDoFluxo.Qa);
            var comReconstruir = await EnviarAsync(_ligada, HttpMethod.Post, Base(c2) + "/etapas/qa/reexecutar", await SessaoAsync(_ligada, c2.Aprovador), new { reconstruir = true });

            comReconstruir.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        [Fact, DisplayName("E4 review r9: Substituir sem motivo (corpo {}) ou com motivo em branco é 400 fluxo.motivo-obrigatorio")]
        public async Task SubstituirSemMotivo()
        {
            var c = await CenaAsync();
            var publicador = await SessaoAsync(_ligada, c.Publicador);

            var vazio = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/substituir", publicador, new { });
            var branco = await EnviarAsync(_ligada, HttpMethod.Post, Base(c) + "/substituir", publicador, new { motivo = "   " });

            vazio.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            branco.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await CodigoAsync(vazio)).Should().Be("fluxo.motivo-obrigatorio");
        }

        [Fact, DisplayName("26: leitura ponta a ponta: Fluxo Superado que recebeu o deploy no qa mostra flagLigadoNoQaAteOProximoDeploy true até o deploy do superador (de outra Entrega) chegar")]
        public async Task FlagLigadoNoQaAteODeployDoSuperador()
        {
            var c = await CenaAsync();
            var superador = await CenaAsync();
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var velho = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                velho.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(100, Agora.AddMinutes(-30)).IsSuccess.Should().BeTrue();
                velho.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("success", Agora.AddMinutes(-29)).IsSuccess.Should().BeTrue();
                velho.Superar(superador.Pipeline.Fluxo.Id, Agora.AddMinutes(-20)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
            var url = $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}";
            var sessao = await SessaoAsync(_ligada, c.Publicador);

            async Task<(bool B2, bool B3)> LerAsync()
            {
                var fatias = (await JsonAsync(await EnviarAsync(_ligada, HttpMethod.Get, url, sessao)))["fluxos"]![0]!["fatias"]!.AsArray();
                bool Flag(string cod) => fatias.Single(f => f!["codigo"]!.GetValue<string>() == cod)!["flagLigadoNoQaAteOProximoDeploy"]!.GetValue<bool>();
                return (Flag("B2"), Flag("B3"));
            }

            (await LerAsync()).Should().Be((true, false));   // superador ainda sem deploy no qa; B3 não tem flag

            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var novo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(superador.Pipeline.Fluxo.PublicId, Ct))!;
                novo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(200, Agora.AddMinutes(-15)).IsSuccess.Should().BeTrue();
                novo.Etapa(EtapaDoFluxo.Qa).AplicarStatusDaPipeline("success", Agora.AddMinutes(-14)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            (await LerAsync()).Should().Be((false, false));  // o deploy do superador desligou o flag
        }
    }
}
