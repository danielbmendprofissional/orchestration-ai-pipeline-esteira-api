using System.ComponentModel;
using System.Net;
using AwesomeAssertions;
using Esteira.Application.Excecoes;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Analises;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Excecoes;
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
    // E3.3 na borda HTTP (critérios 10 a 13, flag, corrida): PostgreSQL real, sessão simulada.
    [Trait("Fatia", "E3")]
    public sealed class AtalhoHttpTests : IClassFixture<ApiDeTeste>
    {
        // Segura as duas requisições depois de lerem a Entrega e antes de gravarem (o perdedor cai no token xmin da Etapa).
        private sealed class RepositorioComBarreira(IEntregaRepositorio interno, Barrier barreira) : IEntregaRepositorio
        {
            public async Task<EntregaEntity?> ObterPorPublicIdAsync(Guid entregaPublicId, CancellationToken cancellationToken = default)
            {
                var entrega = await interno.ObterPorPublicIdAsync(entregaPublicId, cancellationToken);
                if (!barreira.SignalAndWait(TimeSpan.FromSeconds(30), cancellationToken))
                    throw new TimeoutException("A outra requisição não chegou à barreira.");
                return entrega;
            }

            public Task AdicionarAsync(EntregaEntity entrega, CancellationToken cancellationToken = default) => interno.AdicionarAsync(entrega, cancellationToken);
            public Task<FluxoEntity?> ObterFluxoPorPublicIdAsync(Guid fluxoPublicId, CancellationToken cancellationToken = default) => interno.ObterFluxoPorPublicIdAsync(fluxoPublicId, cancellationToken);
            public Task<string?> ObterShaGravadoDoFluxoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.ObterShaGravadoDoFluxoAsync(fluxoId, cancellationToken);
            public Task<bool> FluxoSuperadoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.FluxoSuperadoNoBancoAsync(fluxoId, cancellationToken);
            public Task<bool> QaPuladoNoBancoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.QaPuladoNoBancoAsync(fluxoId, cancellationToken);
            public Task<EtapaDaPipeline?> ObterEtapaPorPipelineAsync(long projetoId, long pipelineGitLabId, CancellationToken cancellationToken = default) => interno.ObterEtapaPorPipelineAsync(projetoId, pipelineGitLabId, cancellationToken);
            public Task RecarregarAsync(EtapaFluxoEntity etapa, CancellationToken cancellationToken = default) => interno.RecarregarAsync(etapa, cancellationToken);
            public void Tocar(EntregaEntity entrega) => interno.Tocar(entrega);
            public void TocarEtapa(EtapaFluxoEntity etapa) => interno.TocarEtapa(etapa);

            public Task<FluxoParaDisparo?> ObterFluxoParaDisparoAsync(long fluxoId, CancellationToken cancellationToken = default) => interno.ObterFluxoParaDisparoAsync(fluxoId, cancellationToken);
            public Task<IReadOnlyList<string>> ListarVersoesDoProjetoAsync(long projetoId, CancellationToken cancellationToken = default) => interno.ListarVersoesDoProjetoAsync(projetoId, cancellationToken);
        }

        // Cria o lote de verdade (Exceções entram na transação do Atalho) e depois falha: nada pode sobrar.
        private sealed class LoteQueCriaEFalha(ICriadorDeLote real) : ICriadorDeLote
        {
            public async Task<Result<int>> CriarAsync(NovoLoteDoAtalho lote, CancellationToken cancellationToken = default)
            {
                var r = await real.CriarAsync(lote, cancellationToken);
                r.IsSuccess.Should().BeTrue();
                r.Value.Should().BeGreaterThan(0);
                return ExcecaoErros.LoteGrandeDemais;
            }
        }

        private readonly InfraestruturaFixture _infra;
        private readonly WebApplicationFactory<Program> _ligada;
        private readonly WebApplicationFactory<Program> _desligada;
        private readonly WebApplicationFactory<Program> _loteFalha;
        private Barrier? _barreira;

        public AtalhoHttpTests(ApiDeTeste api, InfraestruturaFixture infra)
        {
            _infra = infra;
            _ligada = api.WithWebHostBuilder(b => Config(b, "true"));
            _desligada = api.WithWebHostBuilder(b => Config(b, ""));
            _loteFalha = api.WithWebHostBuilder(b =>
            {
                Config(b, "true");
                b.ConfigureTestServices(s =>
                {
                    s.RemoveAll<ICriadorDeLote>();
                    s.AddScoped<ICriadorDeLote>(sp => new LoteQueCriaEFalha(ActivatorUtilities.CreateInstance<CriadorDeLote>(sp)));
                });
            });
        }

        private void Config(Microsoft.AspNetCore.Hosting.IWebHostBuilder b, string e3)
        {
            b.UseSetting("Features:E1b", "true");
            b.UseSetting("Features:E3", e3);
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IEntregaRepositorio>();
                s.AddScoped<IEntregaRepositorio>(sp =>
                {
                    var real = new EntregaRepositorio(sp.GetRequiredService<EsteiraContext>());
                    return _barreira is null ? real : new RepositorioComBarreira(real, _barreira);
                });
            });
        }

        private static string Url(ExcecoesHttp.Cenario c) => $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/atalho";

        private static object Corpo(string? por = "Diretoria", string? motivo = "ordem da diretoria para o hotfix", bool aceitar = false, int? dias = null)
            => new { ordenadoPor = por, motivo, aceitarBloqueantes = aceitar, validaAte = dias is null ? null : DateOnly.FromDateTime(DateTime.UtcNow).AddDays(dias.Value).ToString("yyyy-MM-dd") };

        private async Task<IReadOnlyDictionary<EtapaDoFluxo, EtapaFluxoEntity>> EtapasAsync(ExcecoesHttp.Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return (await ctx.Set<EtapaFluxoEntity>().AsNoTracking().Where(e => e.FluxoId == c.Pipeline.Fluxo.Id).ToListAsync(Ct)).ToDictionary(e => e.Etapa);
        }

        private async Task<int> ExcecoesAsync(ExcecoesHttp.Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<ExcecaoEntity>().CountAsync(e => e.AplicacaoId == c.Id, Ct);
        }

        private async Task<int> AuditoriasDoFluxoAsync(ExcecoesHttp.Cenario c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<RegistroAuditoriaEntity>().AsNoTracking()
                .CountAsync(a => a.EntidadePublicId == c.Pipeline.Fluxo.PublicId && a.Categoria == CategoriaAuditoria.Aprovacao, Ct);
        }

        private Task<ExcecoesHttp.Cenario> CenaAsync(params (SeveridadeAchado Sev, string Regra)[] achados) => new ExcecoesHttp(_infra).CriarAsync(achados);

        private static Task<HttpResponseMessage> Post(WebApplicationFactory<Program> api, string sessao, string url, object corpo) => EnviarAsync(api, HttpMethod.Post, url, sessao, corpo);

        [Fact, DisplayName("10: Publicador usa o Atalho: 200, qa e hml pulada com quem ordenou e motivo, prd aguardando-aprovacao e uma auditoria Aprovacao")]
        public async Task PulaQaHml()
        {
            var c = await CenaAsync();

            var r = await Post(_ligada, await SessaoAsync(_ligada, c.Publicador), Url(c), Corpo());

            r.StatusCode.Should().Be(HttpStatusCode.OK);
            var j = await JsonAsync(r);
            j["excecoesCriadas"]!.GetValue<int>().Should().Be(0);
            j["etapas"]!.AsArray().Select(e => $"{e!["etapa"]}:{e["estado"]}").Should().Equal("qa:pulada", "hml:pulada", "prd:aguardando-aprovacao");
            var etapas = await EtapasAsync(c);
            foreach (var e in new[] { EtapaDoFluxo.Qa, EtapaDoFluxo.Hml })
                (etapas[e].Estado, etapas[e].PuladaPor, etapas[e].PuladaMotivo).Should().Be((EstadoEtapa.Pulada, "Diretoria", "ordem da diretoria para o hotfix"));
            etapas[EtapaDoFluxo.Prd].Estado.Should().Be(EstadoEtapa.AguardandoAprovacao);
            (await AuditoriasDoFluxoAsync(c)).Should().Be(1);
        }

        [Fact, DisplayName("8: Aprovador técnico recebe 403 aprovacao.sem-permissao; Membro de fora (sem papel) e quem não tem papel recebem 404; nada é gravado")]
        public async Task Permissao()
        {
            var c = await CenaAsync();

            var aprovador = await Post(_ligada, await SessaoAsync(_ligada, c.Aprovador), Url(c), Corpo());
            var semPapel = await Post(_ligada, await SessaoAsync(_ligada, "sub-sem-papel-" + Guid.NewGuid()), Url(c), Corpo());

            aprovador.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await CodigoAsync(aprovador)).Should().Be("aprovacao.sem-permissao");
            semPapel.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EtapasAsync(c))[EtapaDoFluxo.Qa].Estado.Should().Be(EstadoEtapa.NaoIniciado);
        }

        [Theory, DisplayName("11: nome ou motivo fora dos limites, ou validaAte acima de 90 dias: 422 aprovacao.corpo-invalido, sem gravar")]
        [InlineData(null, "ordem da diretoria para o hotfix", null)]
        [InlineData("Diretoria", "curto", null)]
        [InlineData("Diretoria", "ordem da diretoria para o hotfix", 91)]
        public async Task CorpoInvalido(string? por, string? motivo, int? dias)
        {
            var c = await CenaAsync();

            var r = await Post(_ligada, await SessaoAsync(_ligada, c.Publicador), Url(c), Corpo(por, motivo, false, dias));

            r.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
            (await CodigoAsync(r)).Should().Be("aprovacao.corpo-invalido");
            (await EtapasAsync(c))[EtapaDoFluxo.Qa].Estado.Should().Be(EstadoEtapa.NaoIniciado);
            (await AuditoriasDoFluxoAsync(c)).Should().Be(0);
        }

        [Fact, DisplayName("12: qa já concluido: 409 atalho.etapa-ja-decidida e o hml segue nao-iniciado")]
        public async Task QaJaDecidida()
        {
            var c = await CenaAsync();
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
                qa.IniciarExecucao(77, Agora.AddMinutes(-5));
                qa.AplicarStatusDaPipeline("success", Agora.AddMinutes(-4));
                var pessoa = PessoaEntity.Criar("sub-dec-" + Guid.NewGuid().ToString("N"), "Dec", "d@x.com", Agora);
                ctx.Add(pessoa);
                await ctx.SaveChangesAsync(Ct);
                qa.Aprovar(pessoa, c.Pipeline.Pessoa.Id, false, null, Agora).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            var r = await Post(_ligada, await SessaoAsync(_ligada, c.Publicador), Url(c), Corpo());

            r.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await CodigoAsync(r)).Should().Be("atalho.etapa-ja-decidida");
            (await EtapasAsync(c))[EtapaDoFluxo.Hml].Estado.Should().Be(EstadoEtapa.NaoIniciado);
        }

        [Fact, DisplayName("13: aceitarBloqueantes com o qa bloqueada cria as Exceções ativas de produção e pula as Etapas na mesma operação")]
        public async Task LoteCriaExcecoes()
        {
            var c = await CenaAsync();
            await new ExcecoesHttp(_infra).BloquearEtapaQaAsync(c, 4321, (SeveridadeAchado.Alta, "regra-a"), (SeveridadeAchado.Critica, "regra-b"));

            var r = await Post(_ligada, await SessaoAsync(_ligada, c.Publicador), Url(c), Corpo(aceitar: true, dias: 30));

            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync(Ct));
            var criadas = (await JsonAsync(r))["excecoesCriadas"]!.GetValue<int>();
            criadas.Should().BeGreaterThan(0);
            (await ExcecoesAsync(c)).Should().Be(criadas);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var ex = await ctx.Set<ExcecaoEntity>().AsNoTracking().Where(e => e.AplicacaoId == c.Id).ToListAsync(Ct);
            ex.Should().OnlyContain(e => e.Estado == EstadoExcecao.Ativa && e.OrdenadaPor == "Diretoria" && e.Ambientes.Contains(AmbienteDeploy.Producao));
            (await EtapasAsync(c))[EtapaDoFluxo.Qa].Estado.Should().Be(EstadoEtapa.Pulada);
        }

        [Fact, DisplayName("13: lote que falha depois de criar as Exceções: nada do Atalho é gravado (Etapas, Exceções e auditoria intactas)")]
        public async Task LoteFalhaAtomico()
        {
            var c = await CenaAsync();
            await new ExcecoesHttp(_infra).BloquearEtapaQaAsync(c, 4322, (SeveridadeAchado.Alta, "regra-a"));

            var r = await Post(_loteFalha, await SessaoAsync(_loteFalha, c.Publicador), Url(c), Corpo(aceitar: true, dias: 30));

            r.StatusCode.Should().NotBe(HttpStatusCode.OK).And.NotBe(HttpStatusCode.InternalServerError);
            (await CodigoAsync(r)).Should().Be("excecao.lote-grande-demais");
            var etapas = await EtapasAsync(c);
            (etapas[EtapaDoFluxo.Qa].Estado, etapas[EtapaDoFluxo.Hml].Estado, etapas[EtapaDoFluxo.Prd].Estado)
                .Should().Be((EstadoEtapa.Bloqueada, EstadoEtapa.NaoIniciado, EstadoEtapa.NaoIniciado));
            (await ExcecoesAsync(c)).Should().Be(0);
            (await AuditoriasDoFluxoAsync(c)).Should().Be(0);
        }

        [Fact, DisplayName("17: Features:E3 desligada: 404 na rota do Atalho e nada gravado")]
        public async Task FlagDesligada()
        {
            var c = await CenaAsync();

            var r = await Post(_desligada, await SessaoAsync(_desligada, c.Publicador), Url(c), Corpo());

            r.StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await EtapasAsync(c))[EtapaDoFluxo.Qa].Estado.Should().Be(EstadoEtapa.NaoIniciado);
        }

        [Fact, DisplayName("15: Atalho × aprovar o qa simultâneos: um 200 e um 409 aprovacao.estado-invalido, nunca 500")]
        public async Task CorridaAtalhoAprovar()
        {
            var c = await CenaAsync();
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                ctx.Add(PessoaEntity.Criar(c.Aprovador, "Aprovadora", $"{c.Aprovador}@x.com", Agora));
                await ctx.SaveChangesAsync(Ct);
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Pipeline.Fluxo.PublicId, Ct))!;
                var qa = fluxo.Etapa(EtapaDoFluxo.Qa);
                qa.IniciarExecucao(88, Agora.AddMinutes(-5));
                qa.AplicarStatusDaPipeline("success", Agora.AddMinutes(-4)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }
            var sAtalho = await SessaoAsync(_ligada, c.Publicador);
            var sAprovar = await SessaoAsync(_ligada, c.Aprovador);
            _barreira = new Barrier(2);
            try
            {
                var aprovarUrl = $"/api/v1/entregas/{c.Pipeline.Entrega.PublicId}/fluxos/{c.Pipeline.Fluxo.PublicId}/etapas/qa/aprovar";
                var rs = await Task.WhenAll(Post(_ligada, sAtalho, Url(c), Corpo()), Post(_ligada, sAprovar, aprovarUrl, new { }));

                rs.Select(r => (int)r.StatusCode).Order().Should().Equal(200, 409);
                (await CodigoAsync(rs.Single(r => r.StatusCode == HttpStatusCode.Conflict))).Should().Be("aprovacao.estado-invalido");
                (await EtapasAsync(c))[EtapaDoFluxo.Qa].Estado.Should().BeOneOf(EstadoEtapa.Pulada, EstadoEtapa.Concluido);
            }
            finally
            {
                _barreira = null;
            }
        }
    }
}
