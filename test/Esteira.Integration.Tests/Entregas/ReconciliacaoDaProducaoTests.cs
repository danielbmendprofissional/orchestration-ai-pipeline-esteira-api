using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Orquestracao;
using Esteira.Application.Eventos;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Application.Interfaces.Usuario;
using Esteira.Data.Common.Persistence;
using Esteira.Data.Entregas;
using Esteira.Data.Fatias;
using Esteira.Domain.Aplicacoes;
using Esteira.Domain.Entregas;
using Esteira.Domain.Fatias;
using Esteira.Integration.Tests.Aplicacoes;
using Esteira.Integration.Tests.Infraestrutura;
using Esteira.Integration.Tests.Pipeline;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Esteira.Integration.Tests.Entregas
{
    // E4 review, PostgreSQL real: a varredura de reconciliação libera a produção ocupada por Fluxo terminal e promove a fila; a trava da
    // Reexecução acha a Ação confirmada pela pipeline nova.
    [Trait("Fatia", "E4")]
    [Collection("ReconciliadorDaProducao")] // a passada varre o banco inteiro: estas classes não rodam em paralelo entre si
    public sealed class ReconciliacaoDaProducaoTests : IAsyncLifetime, IClassFixture<BancoProprio>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime Antes = DateTime.UtcNow.AddHours(-2);

        private sealed class UsuarioDeTeste : IUsuarioAtual
        {
            public string Id => "sistema";
            public string Usuario => Id;
            public string Nome => "Pessoa de teste";
            public string Email => "sistema@x.com";
            public IReadOnlyList<string> Perfis => [];
            public bool EhMor => false;
        }

        private sealed class OpcoesLigadas : IOpcoesDaEntrega, IOpcoesDaOrquestracao
        {
            public bool E1bLigada => true;
            public bool E4Ligada => true;
        }

        private readonly InfraestruturaFixture _infra;
        private IHost _host = default!;

        public ReconciliacaoDaProducaoTests(BancoProprio banco) => _infra = banco.Infra;

        public async ValueTask InitializeAsync()
        {
            _host = HostDeTeste.Criar(_infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(_infra.ConnectionString));
                s.AddScoped<IUsuarioAtual, UsuarioDeTeste>();
                s.AddSingleton(GitLabDaLiberacaoFalso.Novo());
                s.AddSingleton(Substitute.For<IDescarteDoPainel>());
                s.AddSingleton(Substitute.For<IPublicadorDeEventos>());
                s.AddScoped<IOpcoesDaEntrega, OpcoesLigadas>();
                s.AddScoped<IOpcoesDaOrquestracao, OpcoesLigadas>();
            });
            await _host.StartAsync(Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync(CancellationToken.None);
            _host.Dispose();
        }

        private async Task<int> PassadaAsync()
        {
            await using var escopo = _host.Services.CreateAsyncScope();
            return await escopo.ServiceProvider.GetRequiredService<ReconciliadorDaProducao>().ExecutarAsync(Ct);
        }

        [Fact, DisplayName("review E4 (2): prd concluida que ficou ocupando é liberada pela passada, o primeiro da fila assume a produção e ganha a Ação promover; a segunda passada não faz nada")]
        public async Task LiberaEPromove()
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            var a = c.Fluxo;
            var b = await c.OutroFluxoAsync(_infra);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var fluxoA = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(a.PublicId, Ct))!;
                var prd = fluxoA.Etapa(EtapaDoFluxo.Prd);
                prd.IniciarExecucao(9_100_001, Antes).IsSuccess.Should().BeTrue();
                prd.AplicarStatusDaPipeline("success", Antes.AddMinutes(1)).IsSuccess.Should().BeTrue();
                var ocupacao = OcupacaoAmbienteEntity.Reservar(null, c.Projeto.Id, AmbienteDeploy.Producao, a.Id, Antes).Value!;
                ctx.Add(ocupacao);
                ctx.Add(FilaAmbienteEntity.Entrar(ocupacao, [], c.Projeto.Id, AmbienteDeploy.Producao, b.Id, Antes.AddMinutes(2)).Value!);
                await ctx.SaveChangesAsync(Ct);
            }

            (await PassadaAsync()).Should().BeGreaterThanOrEqualTo(1);

            await using var leitura = ContextoDoCadastro.Novo(_infra);
            var ocupante = await leitura.Set<OcupacaoAmbienteEntity>().AsNoTracking().SingleAsync(o => o.ProjetoId == c.Projeto.Id && o.Ambiente == AmbienteDeploy.Producao, Ct);
            ocupante.FluxoId.Should().Be(b.Id);
            (await leitura.Set<FilaAmbienteEntity>().AsNoTracking().AnyAsync(f => f.ProjetoId == c.Projeto.Id, Ct)).Should().BeFalse();
            (await leitura.Set<AcaoBotEntity>().AsNoTracking().AnyAsync(x => x.FluxoId == b.Id && x.Tipo == TipoAcaoBot.Promover && x.Ambiente == AmbienteDeploy.Producao, Ct)).Should().BeTrue();

            (await PassadaAsync()).Should().Be(0, "a ocupação de B (prd não iniciada) não é terminal");
        }

        [Fact, DisplayName("review E4 (1): ObterReexecucaoConfirmadaPorPipeline acha só a reexecutar Confirmada da pipeline no Projeto; depois de solta (Falhou) não acha mais")]
        public async Task AchaReexecucaoConfirmada()
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            var pipeline = 9_200_000 + Random.Shared.Next(1, 90_000);
            await using (var ctx = ContextoDoCadastro.Novo(_infra))
            {
                var acao = AcaoBotEntity.CriarDeFluxo(c.Aplicacao.Id, c.Projeto.Id, c.Fluxo.Id, TipoAcaoBot.Reexecutar, AmbienteDeploy.Hml, 1, c.Pessoa.Id, Antes).Value;
                acao.Iniciar(Antes).IsSuccess.Should().BeTrue();
                acao.RegistrarPipeline(pipeline);
                acao.Confirmar(Antes).IsSuccess.Should().BeTrue();
                ctx.Add(acao);
                await ctx.SaveChangesAsync(Ct);
            }

            await using var ctx2 = ContextoDoCadastro.Novo(_infra);
            var repo = new AcaoBotRepositorio(ctx2);
            (await repo.ObterReexecucaoConfirmadaPorPipelineAsync(c.Projeto.Id, pipeline + 1, Ct)).Should().BeNull();
            (await repo.ObterReexecucaoConfirmadaPorPipelineAsync(c.Projeto.Id + 1, pipeline, Ct)).Should().BeNull();
            var achada = (await repo.ObterReexecucaoConfirmadaPorPipelineAsync(c.Projeto.Id, pipeline, Ct))!;
            achada.Should().NotBeNull();

            achada.SoltarReexecucao("reexecucao.pipeline-falhou", Antes.AddMinutes(1)).IsSuccess.Should().BeTrue();
            await ctx2.SaveChangesAsync(Ct);
            await using var ctx3 = ContextoDoCadastro.Novo(_infra);
            (await new AcaoBotRepositorio(ctx3).ObterReexecucaoConfirmadaPorPipelineAsync(c.Projeto.Id, pipeline, Ct)).Should().BeNull();
        }
    }
}
