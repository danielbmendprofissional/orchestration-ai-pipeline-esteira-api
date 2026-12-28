using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Esteira.Integration.Tests.Pipeline
{
    // Reserva do webhook (PostgreSQL real): a Etapa executando aparece como pendente, o status lido no GitLab a conclui
    // pelo tratador do webhook e ela sai da lista.
    public sealed class ConferenciaDePipelinesBancoTests(InfraestruturaFixture infra)
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private sealed class OpcoesLigadas : IOpcoesDaEntrega
        {
            public bool E1bLigada => true;
        }

        [Theory]
        [InlineData("success", EstadoEtapa.AguardandoAprovacao)]
        [InlineData("failed", EstadoEtapa.Falhou)]
        public async Task Etapa_executando_e_concluida_sem_webhook(string status, EstadoEtapa esperado)
        {
            var pipelineId = ContextoDoCadastro.IdUnico();
            var c = await CenarioDePipeline.CriarAsync(infra);
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
                fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                fluxo.Etapa(EtapaDoFluxo.Qa).IniciarExecucao(pipelineId, DateTime.UtcNow.AddMinutes(-5)).IsSuccess.Should().BeTrue();
                await ctx.SaveChangesAsync(Ct);
            }

            var gitlab = Substitute.For<IGitLab>();
            gitlab.ObterPipelineAsync(default!, default, default, default)
                .ReturnsForAnyArgs(Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(pipelineId, status)));
            using var host = HostDeTeste.Criar(infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(infra.ConnectionString));
                var usuario = Substitute.For<Esteira.Application.Interfaces.Usuario.IUsuarioAtual>();
                usuario.Id.Returns("sistema");
                s.AddSingleton(usuario);
                s.AddSingleton(gitlab);
                s.AddSingleton(Substitute.For<IDescarteDoPainel>());
                s.AddSingleton(Substitute.For<IPublicadorDeEventos>());
                s.AddScoped<IOpcoesDaEntrega, OpcoesLigadas>();
            });

            async Task<IReadOnlyList<PipelinePendente>> PendentesAsync()
            {
                await using var escopo = host.Services.CreateAsyncScope();
                var todos = await escopo.ServiceProvider.GetRequiredService<IPipelinesPendentesQuery>().ListarAsync(Ct);
                return [.. todos.Where(p => p.Caminho == c.Caminho)];
            }

            var pendente = (await PendentesAsync()).Should().ContainSingle().Subject;
            pendente.PipelineId.Should().Be(pipelineId);

            await using (var escopo = host.Services.CreateAsyncScope())
                await escopo.ServiceProvider.GetRequiredService<ConferenciaDePipelines>().ConferirAsync(pendente, Ct);

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var etapa = await leitura.Set<EtapaFluxoEntity>().AsNoTracking()
                .SingleAsync(e => e.PipelineGitLabId == pipelineId, Ct);
            etapa.Estado.Should().Be(esperado);
            (await PendentesAsync()).Should().BeEmpty();
        }
    }
}
