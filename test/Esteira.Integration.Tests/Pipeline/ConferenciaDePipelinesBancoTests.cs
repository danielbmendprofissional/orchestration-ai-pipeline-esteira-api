using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Common.Resultados;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Microsoft.Extensions.Hosting;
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
            using var host = Host(gitlab);
            var pendente = (await PendentesAsync(host, c)).Should().ContainSingle().Subject;
            pendente.PipelineId.Should().Be(pipelineId);

            await using (var escopo = host.Services.CreateAsyncScope())
                await escopo.ServiceProvider.GetRequiredService<ConferenciaDePipelines>().ConferirAsync(pendente, Ct);

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var etapa = await leitura.Set<EtapaFluxoEntity>().AsNoTracking()
                .SingleAsync(e => e.PipelineGitLabId == pipelineId, Ct);
            etapa.Estado.Should().Be(esperado);
            (await PendentesAsync(host, c)).Should().BeEmpty();
        }

        [Theory]
        [InlineData("failed", "pipeline.falhou")]
        [InlineData("canceled", "pipeline.cancelada")]
        public async Task Pipeline_que_morre_antes_do_abrir_leva_a_Etapa_a_falhou(string status, string codigo)
        {
            var pipelineId = ContextoDoCadastro.IdUnico();
            var c = await CenarioDePipeline.CriarAsync(infra);
            long etapaId;
            await using (var ctx = ContextoDoCadastro.Novo(infra))
            {
                var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
                fluxo.RegistrarSha(CenarioDePipeline.Sha).IsSuccess.Should().BeTrue();
                etapaId = fluxo.Etapa(EtapaDoFluxo.Qa).Id;
                var acao = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projeto.Id, fluxo.Id, TipoAcaoBot.DispararFluxo, AmbienteDeploy.Qa, 1, c.Pessoa.Id, DateTime.UtcNow).Value;
                acao.Iniciar(DateTime.UtcNow).IsSuccess.Should().BeTrue();
                acao.RegistrarPipeline(pipelineId);
                acao.Confirmar(DateTime.UtcNow).IsSuccess.Should().BeTrue();
                ctx.Add(acao);
                await ctx.SaveChangesAsync(Ct);
            }

            var gitlab = Substitute.For<IGitLab>();
            gitlab.ObterPipelineAsync(default!, default, default, default)
                .ReturnsForAnyArgs(Result<PipelineGitLabDto>.Sucesso(new PipelineGitLabDto(pipelineId, status)));
            var orquestrador = Substitute.For<IOrquestradorDoFluxo>();
            orquestrador.Ativo.Returns(true);
            using var host = Host(gitlab, orquestrador);

            var pendente = (await PendentesAsync(host, c)).Should().ContainSingle().Subject;
            pendente.PipelineId.Should().Be(pipelineId);

            await using (var escopo = host.Services.CreateAsyncScope())
                await escopo.ServiceProvider.GetRequiredService<ConferenciaDePipelines>().ConferirAsync(pendente, Ct);

            await using var leitura = ContextoDoCadastro.Novo(infra);
            var etapa = await leitura.Set<EtapaFluxoEntity>().AsNoTracking().SingleAsync(e => e.Id == etapaId, Ct);
            (etapa.Estado, etapa.CodigoFalha).Should().Be((EstadoEtapa.Falhou, codigo));
            (await PendentesAsync(host, c)).Should().BeEmpty();
        }

        private IHost Host(IGitLab gitlab, IOrquestradorDoFluxo? orquestrador = null)
            => HostDeTeste.Criar(infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(infra.ConnectionString));
                var usuario = Substitute.For<Esteira.Application.Interfaces.Usuario.IUsuarioAtual>();
                usuario.Id.Returns("sistema");
                s.AddSingleton(usuario);
                s.AddSingleton(gitlab);
                s.AddSingleton(Substitute.For<IDescarteDoPainel>());
                s.AddSingleton(Substitute.For<IPublicadorDeEventos>());
                s.AddScoped<IOpcoesDaEntrega, OpcoesLigadas>();
                if (orquestrador is not null)
                    s.AddSingleton(orquestrador);
            });

        private static async Task<IReadOnlyList<PipelinePendente>> PendentesAsync(IHost host, CenarioDePipeline c)
        {
            await using var escopo = host.Services.CreateAsyncScope();
            var todos = await escopo.ServiceProvider.GetRequiredService<IPipelinesPendentesQuery>().ListarAsync(Ct);
            return [.. todos.Where(p => p.Caminho == c.Caminho)];
        }
    }
}
