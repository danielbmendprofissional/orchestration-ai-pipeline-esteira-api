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
    // E4b.7 (achado da E4b.4, critério 8): a prd concluída que chega pelo ReconciliadorDaProducao (a ocupação ficou presa) também pede a Ação `rotular`.
    [Trait("Fatia", "E4b")]
    [Collection("ReconciliadorDaProducao")] // a passada varre o banco inteiro: estas classes não rodam em paralelo entre si
    public sealed class ReconciliadorRotuloE4bTests : IAsyncLifetime, IClassFixture<BancoProprio>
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

        private sealed class Opcoes(bool e4b) : IOpcoesDaEntrega, IOpcoesDaOrquestracao
        {
            public bool E1bLigada => true;
            public bool E4Ligada => true;
            public bool E4bLigada => e4b;
        }

        private readonly InfraestruturaFixture _infra;
        private IHost _host = default!;
        private bool _e4b = true;

        public ReconciliadorRotuloE4bTests(BancoProprio banco) => _infra = banco.Infra;

        public async ValueTask InitializeAsync()
        {
            _host = HostDeTeste.Criar(_infra, HostDeTeste.AmbienteUnico(), servicos: s =>
            {
                s.AddDbContext<EsteiraReadContext>(o => o.UsarPostgres(_infra.ConnectionString));
                s.AddScoped<IUsuarioAtual, UsuarioDeTeste>();
                s.AddSingleton(GitLabDaLiberacaoFalso.Novo());
                s.AddSingleton(Substitute.For<IDescarteDoPainel>());
                s.AddSingleton(Substitute.For<IPublicadorDeEventos>());
                s.AddScoped<IOpcoesDaEntrega>(_ => new Opcoes(_e4b));
                s.AddScoped<IOpcoesDaOrquestracao>(_ => new Opcoes(_e4b));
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

        // Fluxo A com número, prd concluída e a produção ainda ocupada por ele (o que o webhook perdido deixaria).
        private async Task<CenarioDePipeline> PrdConcluidaPresaAsync(bool comNumero = true)
        {
            var c = await CenarioDePipeline.CriarAsync(_infra);
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            var fluxo = (await new EntregaRepositorio(ctx).ObterFluxoPorPublicIdAsync(c.Fluxo.PublicId, Ct))!;
            var prd = fluxo.Etapa(EtapaDoFluxo.Prd);
            prd.IniciarExecucao(9_300_000 + Random.Shared.Next(1, 90_000), Antes).IsSuccess.Should().BeTrue();
            prd.AplicarStatusDaPipeline("success", Antes.AddMinutes(1)).IsSuccess.Should().BeTrue();
            if (comNumero)
                fluxo.AtribuirVersao(VersaoPublicada.Criar("1.0.0").Value).IsSuccess.Should().BeTrue();
            ctx.Add(OcupacaoAmbienteEntity.Reservar(null, c.Projeto.Id, AmbienteDeploy.Producao, c.Fluxo.Id, Antes).Value!);
            await ctx.SaveChangesAsync(Ct);
            return c;
        }

        private async Task<List<AcaoBotEntity>> RotularAsync(CenarioDePipeline c)
        {
            await using var ctx = ContextoDoCadastro.Novo(_infra);
            return await ctx.Set<AcaoBotEntity>().AsNoTracking().Where(a => a.FluxoId == c.Fluxo.Id && a.Tipo == TipoAcaoBot.Rotular).ToListAsync(Ct);
        }

        [Fact, DisplayName("8: prd concluída que chega pela reconciliação pede a Ação rotular (tentativa 0); a segunda passada não duplica")]
        public async Task ReconciliadorPedeRotular()
        {
            var c = await PrdConcluidaPresaAsync();

            // Sem exigir a contagem da passada: o serviço de reconciliação de outro host de teste (roda ao iniciar) pode ter liberado esta ocupação antes.
            await PassadaAsync();

            var acoes = await RotularAsync(c);
            acoes.Should().ContainSingle();
            acoes[0].Ambiente.Should().Be(AmbienteDeploy.Producao);
            acoes[0].ChaveIdempotencia.Should().EndWith(":rotular:producao:0");
            await PassadaAsync();
            (await RotularAsync(c)).Should().ContainSingle();
        }

        [Fact, DisplayName("8/16: sem número (Fluxo sem versão) a reconciliação não pede rotular")]
        public async Task SemNumeroNaoPede()
        {
            var c = await PrdConcluidaPresaAsync(comNumero: false);

            await PassadaAsync();

            (await RotularAsync(c)).Should().BeEmpty();
        }

        [Fact, DisplayName("16: com Features:E4b desligada a reconciliação libera a produção e não pede rotular")]
        public async Task FlagDesligadaNaoPede()
        {
            _e4b = false;
            var c = await PrdConcluidaPresaAsync();

            await PassadaAsync();

            await using var ctx = ContextoDoCadastro.Novo(_infra);
            (await ctx.Set<OcupacaoAmbienteEntity>().AsNoTracking().AnyAsync(o => o.FluxoId == c.Fluxo.Id, Ct)).Should().BeFalse("a produção foi liberada");
            (await RotularAsync(c)).Should().BeEmpty();
        }
    }
}
