using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Aplicacoes;
using Esteira.Application.Fatias;
using Esteira.Application.Fatias.Decisoes;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.UnitOfWork;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Data.Aplicacoes;
using Esteira.Data.Common.Persistence;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Esteira.Integration.Tests.Fatias
{
    // P2c.2, critério 8 (corrida): dois Reabrir disparados juntos na mesma Fatia em correção deixam uma só Ação por MR e
    // ambos recebem a mesma Ação, nunca erro. Postgres real: trava pg_advisory_xact_lock + índice único da chave.
    [Trait("Fatia", "P2c")]
    public class ReabrirConcorrenteIntegracaoTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed record Cenario(long AppId, Guid AppPublicId, string Sub, AplicacaoNoPainel App);

        private async Task<Cenario> CriarCenarioAsync()
        {
            await using var ctx = ContextoDoCadastro.Novo(infra);
            var app = AplicacaoEntity.Criar("App", ContextoDoCadastro.SiglaUnica(), ContextoDoCadastro.IdUnico(), "g").Value;
            ctx.Add(app);
            await ctx.SaveChangesAsync(Ct);
            var projeto = ProjetoEntity.Criar(app.Id, ContextoDoCadastro.IdUnico(), "g/api", "api", Stack.Dotnet);
            var sub = Guid.NewGuid().ToString();
            ctx.AddRange(projeto, PessoaEntity.Criar(sub, "Ana", "a@x.com", DateTime.UtcNow));
            await ctx.SaveChangesAsync(Ct);
            var noPainel = new AplicacaoNoPainel(app.PublicId, "App", app.Sigla, "g", 10, "g/ws",
                [new ProjetoNoPainel(RepositorioFatia.Api, projeto.ProjetoGitLabId, "g/api", projeto.Id)]);
            return new Cenario(app.Id, app.PublicId, sub, noPainel);
        }

        private static PreparadorDeDecisao Preparador(Cenario c)
        {
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns(c.Sub);
            var acesso = Substitute.For<IAcessoAplicacaoQuery>();
            acesso.ResolverIdAsync(c.AppPublicId, Arg.Any<CancellationToken>()).Returns(c.AppId);
            var autorizacao = Substitute.For<IAutorizacaoAplicacao>();
            autorizacao.AutorizarAsync(c.AppId, OperacaoAplicacao.DecidirFatia, Arg.Any<CancellationToken>()).Returns(Result.Sucesso());
            var apps = Substitute.For<IPainelAplicacaoQuery>();
            apps.ListarVisiveisAsync(c.Sub, Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([c.App]);
            var painel = Substitute.For<IPainelDeFatias>();
            var fatia = new FatiaLida("P2C", "Reabrir", "—", true, [RepositorioFatia.Api], "alto", true, "specs/x.md", 7,
                new ResultadoDeEstado(EstadoDaFatia.EmRevisao, "em correção", true, false), false,
                new DetalheDaFatia(null, null, [], [], [new MrDaGaveta(RepositorioFatia.Api, 3, "P2c — Reabrir", "closed", "feature/p2c", null)]));
            painel.ObterFrescoAsync(Arg.Any<AplicacaoDoPainel>(), Arg.Any<CancellationToken>())
                .Returns(new ResultadoDoPainel("x", SituacaoDoPainel.Ok, [fatia], DateTimeOffset.UtcNow, false, null));
            return new PreparadorDeDecisao(acesso, autorizacao, apps, painel, usuario);
        }

        private static async Task<Result<AcoesPedidasDto>> ReabrirAsync(IHost host, Cenario c, Barrier largada)
        {
            await using var escopo = host.Services.CreateAsyncScope();
            var sp = escopo.ServiceProvider;
            var usuario = Substitute.For<IUsuarioAtual>();
            usuario.Id.Returns(c.Sub);
            var auditoria = new AuditoriaEf(sp.GetRequiredService<EsteiraContext>(), usuario, TimeProvider.System);
            var handler = new ReabrirFatiaHandler(Preparador(c), sp.GetRequiredService<IPessoaRepositorio>(), sp.GetRequiredService<IAcaoBotRepositorio>(),
                sp.GetRequiredService<IUnitOfWork>(), auditoria, sp.GetRequiredService<IPublishEndpoint>(), TimeProvider.System);
            largada.SignalAndWait(Ct);
            return await handler.Handle(new ReabrirFatiaCommand(c.AppPublicId, "P2C"), Ct);
        }

        [Fact, DisplayName("8: dois Reabrir em paralelo na mesma Fatia deixam uma só Ação por MR e devolvem a mesma Ação aos dois")]
        public async Task Reabrir_paralelos_deixam_uma_acao()
        {
            using var host = HostDeTeste.Criar(infra, HostDeTeste.AmbienteUnico());
            await host.StartAsync(Ct);

            for (var rodada = 0; rodada < 15; rodada++)
            {
                var c = await CriarCenarioAsync();
                var largada = new Barrier(2);

                var resultados = await Task.WhenAll(
                    Task.Run(() => ReabrirAsync(host, c, largada), Ct),
                    Task.Run(() => ReabrirAsync(host, c, largada), Ct));

                resultados.Should().OnlyContain(r => r.IsSuccess, $"rodada {rodada}");
                resultados[0].Value.Acoes.Select(a => a.Id).Should().Equal(resultados[1].Value.Acoes.Select(a => a.Id));
                await using var ctx = ContextoDoCadastro.Novo(infra);
                var gravadas = await ctx.Set<AcaoBotEntity>().Where(a => a.AplicacaoId == c.AppId).ToListAsync(Ct);
                gravadas.Should().ContainSingle($"rodada {rodada}").Which.Tipo.Should().Be(TipoAcaoBot.Reabrir);
            }

            await host.StopAsync(Ct);
        }
    }
}
