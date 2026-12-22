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
    // E4 review (1), PostgreSQL real: webhook e reconciliador não têm sessão (IUsuarioAtual.Id nulo). A promoção do primeiro da fila da
    // produção audita com origem Pipeline/Bot (ator fixo), nunca `tela` sem autor (que lançaria).
    [Trait("Fatia", "E4")]
    public sealed class OrquestracaoSemUsuarioTests : IAsyncLifetime, IClassFixture<BancoProprio>
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;
        private static readonly DateTime Antes = DateTime.UtcNow.AddHours(-2);

        private sealed class UsuarioSemSessao : IUsuarioAtual
        {
            public string? Id => null;
            public string Usuario => string.Empty;
            public string Nome => string.Empty;
            public string Email => string.Empty;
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

        public OrquestracaoSemUsuarioTests(BancoProprio banco) => _infra = banco.Infra;

        public async ValueTask InitializeAsync()
        {
            _host = HostDeTeste.Criar(_infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(_infra.ConnectionString));
                s.AddScoped<IUsuarioAtual, UsuarioSemSessao>();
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

        // A ocupa a produção (prd em execução com a pipeline dada, ou já concluída) e B espera na fila.
        private async Task<(CenarioDePipeline C, FluxoEntity A, FluxoEntity B)> CenaAsync(long pipeline, bool concluida)
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            var a = c.Fluxo;
            var b = await c.OutroFluxoAsync(_infra);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxoA = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(a.PublicId, Ct))!;
            var prd = fluxoA.Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(pipeline, Antes).IsSuccess.Should().BeTrue();
            if (concluida)
                prd.AplicarStatusDaPipeline("success", Antes.AddMinutes(1)).IsSuccess.Should().BeTrue();
            var ocupacao = OcupacaoAmbienteEntity.Reservar(null, c.Projeto.Id, AmbienteDeploy.Producao, a.Id, Antes).Value!;
            ctx.Add(ocupacao);
            ctx.Add(FilaAmbienteEntity.Entrar(ocupacao, [], c.Projeto.Id, AmbienteDeploy.Producao, b.Id, Antes.AddMinutes(2)).Value!);
            await ctx.SaveChangesAsync(Ct);
            return (c, a, b);
        }

        private async Task ConferirPromocaoAsync(CenarioDePipeline c, FluxoEntity b, OrigemAuditoria origem, string autor)
        {
            await using var leitura = ContextoDoCadastro.Novo(_infra);
            var ocupante = await leitura.Set<OcupacaoAmbienteEntity>().AsNoTracking().SingleAsync(o => o.ProjetoId == c.Projeto.Id && o.Ambiente == AmbienteDeploy.Producao, Ct);
            ocupante.FluxoId.Should().Be(b.Id, "o primeiro da fila assume a produção");
            (await leitura.Set<AcaoBotEntity>().AsNoTracking().AnyAsync(x => x.FluxoId == b.Id && x.Tipo == TipoAcaoBot.Promover && x.Ambiente == AmbienteDeploy.Producao, Ct)).Should().BeTrue();
            var registros = await leitura.Set<RegistroAuditoriaEntity>().AsNoTracking().Where(r => r.EntidadePublicId == b.PublicId).ToListAsync(Ct);
            registros.Should().NotBeEmpty();
            registros.Should().OnlyContain(r => r.Origem == origem && r.Usuario == autor);
        }

        [Fact, DisplayName("review E4 (1): webhook da prd concluída (sem usuário) promove o primeiro da fila e audita com origem pipeline")]
        public async Task WebhookSemUsuario()
        {
            var pipeline = 9_300_000 + Random.Shared.Next(1, 90_000);
            var (c, _, b) = await CenaAsync(pipeline, concluida: false);

            await using (var escopo = _host.Services.CreateAsyncScope())
            {
                var fim = DateTime.UtcNow.AddMinutes(-1).ToString("yyyy-MM-dd HH:mm:ss") + " UTC";
                var corpo = $$$"""{"object_attributes":{"id":{{{pipeline}}},"status":"success","ref":"main","sha":"{{{CenarioDePipeline.Sha}}}","finished_at":"{{{fim}}}"},"project":{"path_with_namespace":"{{{c.Caminho}}}"}}""";
                var r = await escopo.ServiceProvider.GetRequiredService<ITratadorDeWebhookGitLab>().TratarAsync("Pipeline Hook", corpo, Ct);
                r.IsSuccess.Should().BeTrue();
            }

            await ConferirPromocaoAsync(c, b, OrigemAuditoria.Pipeline, "webhook-gitlab");
        }

        [Fact, DisplayName("review E4 (1): reconciliador (sem usuário) promove o primeiro da fila e audita com origem bot")]
        public async Task ReconciliadorSemUsuario()
        {
            var (c, _, b) = await CenaAsync(9_400_000 + Random.Shared.Next(1, 90_000), concluida: true);

            await using (var escopo = _host.Services.CreateAsyncScope())
                (await escopo.ServiceProvider.GetRequiredService<ReconciliadorDaProducao>().ExecutarAsync(Ct)).Should().BeGreaterThanOrEqualTo(1);

            await ConferirPromocaoAsync(c, b, OrigemAuditoria.Bot, "bot-esteira");
        }
    }
}
