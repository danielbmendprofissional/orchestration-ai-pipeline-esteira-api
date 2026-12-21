using System.ComponentModel;
using AwesomeAssertions;
using Esteira.Application.Entregas;
using Esteira.Application.Entregas.Liberacao;
using Esteira.Application.Fatias;
using Esteira.Application.Interfaces.Aplicacoes;
using Esteira.Application.Interfaces.Fatias;
using Esteira.Application.Interfaces.Integracoes;
using Esteira.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Esteira.Application.Tests.Entregas.Liberacao
{
    // E8b.4 (critérios 9 e 11): o serviço em segundo plano roda o lembrete a cada `Limpeza:IntervaloDoLembreteMinutos` (padrão 360), um escopo
    // por passada, e uma passada que falha nunca derruba o host.
    [Trait("Fatia", "E8b")]
    public class LembreteDeLimpezaServiceE8bTests
    {
        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        private static LembreteDeLimpeza Lembrete(IPainelAplicacaoQuery apps, IOpcoesDaEntrega opcoes)
            => new(Substitute.For<IGitLab>(), apps, Substitute.For<ILiberacoesDoPainelQuery>(), Substitute.For<IPainelDeFatias>(), opcoes,
                TimeProvider.System, NullLogger<LembreteDeLimpeza>.Instance);

        [Fact, DisplayName("11: a passada chama o lembrete (que só age com Features:E8b) e o intervalo padrão é de 360 minutos")]
        public async Task RodaUmaPassada()
        {
            var opcoes = Substitute.For<IOpcoesDaEntrega>();
            opcoes.E8bLigada.Returns(true);
            var apps = Substitute.For<IPainelAplicacaoQuery>();
            apps.ListarVisiveisAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>()).Returns([]);
            var escopos = new ServiceCollection().AddScoped(_ => Lembrete(apps, opcoes)).AddScoped(_ => opcoes).BuildServiceProvider();
            using var servico = new LembreteDeLimpezaService(escopos.GetRequiredService<IServiceScopeFactory>(), NullLogger<LembreteDeLimpezaService>.Instance);

            await servico.StartAsync(Ct);
            await Task.Delay(300, Ct);
            await servico.StopAsync(Ct);

            await apps.Received(1).ListarVisiveisAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>());
            IOpcoesDaEntrega padrao = new OpcoesPadrao();
            padrao.IntervaloDoLembreteDeLimpezaMinutos.Should().Be(360);
        }

        private sealed class OpcoesPadrao : IOpcoesDaEntrega
        {
            public bool E1bLigada => false;
        }

        [Fact, DisplayName("9: uma passada que falha não derruba o host: o serviço segue de pé e para limpo")]
        public async Task PassadaQueFalhaNaoDerruba()
        {
            var apps = Substitute.For<IPainelAplicacaoQuery>();
            var opcoes = Substitute.For<IOpcoesDaEntrega>();
            opcoes.E8bLigada.Returns(true);
            apps.ListarVisiveisAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<AplicacaoNoPainel>>(_ => throw new InvalidOperationException("banco fora"));
            var escopos = new ServiceCollection().AddScoped(_ => Lembrete(apps, opcoes)).AddScoped(_ => opcoes).BuildServiceProvider();
            using var servico = new LembreteDeLimpezaService(escopos.GetRequiredService<IServiceScopeFactory>(), NullLogger<LembreteDeLimpezaService>.Instance);

            await servico.StartAsync(Ct);
            await Task.Delay(300, Ct);

            servico.ExecuteTask!.IsFaulted.Should().BeFalse();
            await apps.Received(1).ListarVisiveisAsync(Arg.Any<string>(), true, Arg.Any<CancellationToken>());
            await servico.StopAsync(Ct);
        }
    }
}
